using System.Runtime.CompilerServices;
using HandPegApp.Models;
using HandPegApp.Services;

namespace HandPegApp.Shell;

/// <summary>
/// Per-window hot-path caches and scratch buffers (transport bar fit, rendering dedup, loop bounds, hover preview,
/// ruler marker arrays, player overlay scratch) kept outside <see cref="MainWindow"/>'s field budget.
/// </summary>
internal sealed class WindowHotCache
{
    private static readonly ConditionalWeakTable<MainWindow, WindowHotCache> Instances = new();

    public static WindowHotCache For(MainWindow window) => Instances.GetOrCreateValue(window);

    public double LastTransportFitWidth = double.NaN;
    public double LastTransportRight = double.NaN;

    public TimeSpan LastFollowRender = TimeSpan.MinValue;
    public (GpuPreviewEngine? Engine, double From, double To) LastLoopSent;

    public readonly List<Layer> PlayerClipsScratch = [];
    public readonly HashSet<int> PlayerTracksScratch = [];

    public (ThumbnailSheet? Sheet, int Cell, double Width, double Height, double OffsetX, string Time) SliderHover = (null, -1, -1, -1, double.NaN, "");

    public double[] CachedMarkerSeconds = [];
    public double[] CachedHighlightSeconds = [];
}
