namespace HandPegApp.Services;

/// <summary>
/// Pass 6.0.4: the game-agnostic cues of consecutive VOD keyframes (BGRA, any size; 320 x 180 from the scanner) on a 32 x 18 cell grid:
/// static border HUD persistence (strong edges along the borders present in this and the previous two frames, their cells unchanged),
/// central motion, edge densities and luma; and <see cref="Describe"/>, the deterministic embedding used until MobileCLIP is downloaded.
/// One analyzer per scan, fed in time order (it keeps the previous frames' grids). Pure apart from that history; not thread-safe.
/// </summary>
public sealed class VodFrameAnalyzer
{
    /// <summary>The cue grid.</summary>
    public const int Columns = 32, Rows = 18;

    /// <summary>A cell is an edge cell at this mean luma gradient (0-1 units) or above.</summary>
    public const float EdgeLevel = 0.06f;

    // Border band of the grid (HUD zone): three rows top and bottom, four columns each side.
    private const int BandRows = 3, BandColumns = 4;

    private readonly Queue<bool[]> _edgeHistory = new();
    private float[]? _previousLuma;

    /// <summary>The cues of the next frame (<paramref name="seconds"/> its time) with <paramref name="embedding"/> (null: <see cref="Describe"/>).</summary>
    public VodSample Analyze(double seconds, ReadOnlySpan<byte> bgra, int width, int height, float[]? embedding = null, double audio = double.NaN)
    {
        var (luma, gradient) = Grids(bgra, width, height);
        var edges = new bool[luma.Length];
        int edgeCells = 0, centreCells = 0, centreEdges = 0, bandStable = 0, bandCells = 0;
        double motion = 0, lumaSum = 0;
        for (var y = 0; y < Rows; y++)
        {
            for (var x = 0; x < Columns; x++)
            {
                var i = y * Columns + x;
                edges[i] = gradient[i] >= EdgeLevel;
                lumaSum += luma[i];
                if (edges[i])
                    edgeCells++;
                var band = y < BandRows || y >= Rows - BandRows || x < BandColumns || x >= Columns - BandColumns;
                if (band)
                {
                    bandCells++;
                    if (edges[i])
                    {
                        var unchanged = _previousLuma is { } was && Math.Abs(was[i] - luma[i]) < 0.04f;
                        if (unchanged && _edgeHistory.Count > 0 && _edgeHistory.All(h => h[i]))
                            bandStable++;
                    }
                }
                else
                {
                    centreCells++;
                    if (edges[i])
                        centreEdges++;
                    if (_previousLuma is { } was)
                        motion += Math.Abs(was[i] - luma[i]);
                }
            }
        }

        // A HUD fills a tenth of the band or more with lasting detail; motion saturates at a mean central change of 0.12.
        var hud = Math.Clamp(bandStable / Math.Max(0.1 * bandCells, 1), 0, 1);
        var moving = _previousLuma is null ? 0 : Math.Clamp(motion / Math.Max(centreCells, 1) / 0.12, 0, 1);
        _previousLuma = luma;
        _edgeHistory.Enqueue(edges);
        while (_edgeHistory.Count > 2)
            _edgeHistory.Dequeue();
        return new VodSample(seconds, embedding ?? Describe(bgra, width, height))
        {
            Hud = Math.Round(hud, 4),
            Motion = Math.Round(moving, 4),
            Edges = Math.Round((double)edgeCells / luma.Length, 4),
            CenterEdges = Math.Round((double)centreEdges / Math.Max(centreCells, 1), 4),
            Luma = Math.Round(lumaSum / luma.Length, 4),
            Audio = audio,
        };
    }

    /// <summary>
    /// The deterministic embedding: a 4 x 4 grid of mean red, green, blue and edge energy (64 values), centred and L2-normalized, so two
    /// frames of one game's look score high and different games low. Pure.
    /// </summary>
    public static float[] Describe(ReadOnlySpan<byte> bgra, int width, int height)
    {
        Check(bgra, width, height);
        var sums = new double[64];
        var counts = new int[16];
        for (var y = 0; y < height; y++)
        {
            var gy = Math.Min(y * 4 / height, 3);
            for (var x = 0; x < width; x++)
            {
                var gx = Math.Min(x * 4 / width, 3);
                var cell = gy * 4 + gx;
                var p = (y * width + x) * 4;
                var right = (y * width + Math.Min(x + 1, width - 1)) * 4;
                var below = (Math.Min(y + 1, height - 1) * width + x) * 4;
                sums[cell * 4] += bgra[p + 2];
                sums[cell * 4 + 1] += bgra[p + 1];
                sums[cell * 4 + 2] += bgra[p];
                sums[cell * 4 + 3] += Math.Abs(Luma(bgra, p) - Luma(bgra, right)) + Math.Abs(Luma(bgra, p) - Luma(bgra, below));
                counts[cell]++;
            }
        }

        var vector = new float[64];
        var mean = 0.0;
        for (var i = 0; i < 64; i++)
        {
            // Colours in 0-1; edge energy weighted up so layout detail counts beside colour.
            var value = sums[i] / Math.Max(counts[i / 4], 1) / 255.0 * (i % 4 == 3 ? 4 : 1);
            vector[i] = (float)value;
            mean += value / 64;
        }

        for (var i = 0; i < 64; i++)
            vector[i] -= (float)mean;
        Compositor.AiBridge.VodEmbedding.Normalize(vector);
        return vector;
    }

    // Mean luma and mean luma gradient per cell (0-1).
    private static (float[] Luma, float[] Gradient) Grids(ReadOnlySpan<byte> bgra, int width, int height)
    {
        Check(bgra, width, height);
        var luma = new float[Columns * Rows];
        var gradient = new float[Columns * Rows];
        var counts = new int[Columns * Rows];
        for (var y = 0; y < height; y++)
        {
            var cy = Math.Min(y * Rows / height, Rows - 1);
            for (var x = 0; x < width; x++)
            {
                var cell = cy * Columns + Math.Min(x * Columns / width, Columns - 1);
                var p = (y * width + x) * 4;
                var l = Luma(bgra, p);
                var dx = Math.Abs(l - Luma(bgra, (y * width + Math.Min(x + 1, width - 1)) * 4));
                var dy = Math.Abs(l - Luma(bgra, (Math.Min(y + 1, height - 1) * width + x) * 4));
                luma[cell] += l;
                gradient[cell] += dx + dy;
                counts[cell]++;
            }
        }

        for (var i = 0; i < luma.Length; i++)
        {
            var n = Math.Max(counts[i], 1);
            luma[i] /= n;
            gradient[i] /= n;
        }

        return (luma, gradient);
    }

    private static float Luma(ReadOnlySpan<byte> bgra, int p) => (0.0722f * bgra[p] + 0.7152f * bgra[p + 1] + 0.2126f * bgra[p + 2]) / 255f;

    private static void Check(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            throw new ArgumentException("A VOD frame is tightly packed BGRA, width x height.");
    }
}
