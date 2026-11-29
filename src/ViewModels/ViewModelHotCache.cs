using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;

namespace HandPegApp.ViewModels;

/// <summary>
/// Per-view-model hot-path caches (formatted timecode strings, playhead video lookup, directory write-access probe)
/// kept outside <see cref="MainViewModel"/>'s field budget and tab-state field audit.
/// </summary>
internal sealed class ViewModelHotCache
{
    private static readonly ConditionalWeakTable<MainViewModel, ViewModelHotCache> Instances = new();

    public static readonly ConcurrentDictionary<string, bool> WritableFolders = new(StringComparer.OrdinalIgnoreCase);

    public static ViewModelHotCache For(MainViewModel vm) => Instances.GetOrCreateValue(vm);

    public (double Ms, bool Frames, double Rate, string Text) PositionText = (double.NaN, false, 0, "");
    public (double Ms, bool Frames, double Rate, string Text) DurationText = (double.NaN, false, 0, "");
    public (TimelineDocument? Doc, int TracksVersion, double Seconds, Layer? View) VideoView;
}
