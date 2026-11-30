using System.Diagnostics;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0.3: many-stream decode (striping, live tile downscale, pool scaling; MultiGpu.Striping.cs, DecodeTiles.cs) -----
//
// PlanStreams runs on the compositor thread before each new scene draws (CompositorWorker.PlanStreamsFor): it notes which layers a healthy
// cross-adapter lane decodes (Resolve then asks no visible or play-ahead frame for them, RemoteDecode), sets each source's DecodeFrame1
// output divisor from its layers' boxes on screen (TileDownscale; FrameCache.SetFinest evicts coarser frames the moment a source wants finer
// ones) and grows the decode lanes for many concurrent videos (StreamScaling). The cross-adapter producer plans its mirrored scene the same
// way with no healthy lane (it decodes every layer it is given) and asks play-ahead frames for them (RequestAhead).

internal sealed partial class DecoderPool
{
    // Lane-owned layers of the planned scene (clip key -> lane) and the lanes healthy then (bitmap); compositor thread only.
    private readonly Dictionary<long, int> _remote = [];
    private int _healthyLanes;
    private int _startLanes;
    private long _remoteSkips;
    private readonly List<SourceState> _planned = [];

    /// <summary>Visible and play-ahead decodes the primary left to a healthy cross-adapter lane (diagnostics, goldens).</summary>
    public long RemoteSkips => Volatile.Read(ref _remoteSkips);

    /// <summary>The open-decoder capacity for the videos now on screen (StreamScaling: 12, growing past six concurrent videos).</summary>
    public int Capacity => StreamScaling.Capacity(Volatile.Read(ref _videosShown));

    /// <summary>Decode lane threads running (grown, never shrunk, by <see cref="EnsureLanes"/>).</summary>
    public int LaneCount
    {
        get
        {
            lock (_gate)
                return _lanes.Count;
        }
    }

    /// <summary>
    /// Plans a new scene: lane ownership (<paramref name="healthyLanes"/>: the cross-adapter lanes whose frames the inbox adopts, 0 for none),
    /// each shown source's DecodeFrame1 divisor and the lane count. Compositor thread, before the scene's layers are resolved.
    /// </summary>
    public void PlanStreams(in FrameSceneHeader header, ReadOnlySpan<GpuLayerDescriptor> layers, int healthyLanes, TurboDisableBits disabled = TurboDisableBits.None)
    {
        _remote.Clear();
        _healthyLanes = healthyLanes;
        var videos = 0;
        foreach (ref readonly var layer in layers)
        {
            if (layer.SourceKind != (int)GpuSourceKind.Media || (layer.Flags & GpuLayerDescriptor.FlagVisible) == 0)
                continue;
            videos++;
            if (healthyLanes != 0 && DecodeStriping.LaneOf(layer.Flags) is var lane and >= 0)
                _remote[layer.ClipKey] = lane;
        }

        var exact = (header.Flags & FrameSceneHeader.FlagExactFrames) != 0;
        var live = !exact && (header.IsPlaying != 0 || (header.Flags & FrameSceneHeader.FlagScrubbing) != 0) && header.ViewMode == 0
                   && (disabled & TurboDisableBits.Downscale) == 0 && videos >= TileDownscale.MinimumVideos;
        PlanDivisors(header, layers, live, videos);
        EnsureLanes(videos);
    }

    /// <summary>
    /// The producer's play-ahead (it draws nothing, so Resolve never asks it): the frames ~1/3 s past <paramref name="seconds"/> of a mirrored
    /// layer, decoded and handed across before the playhead reaches them.
    /// </summary>
    public void RequestAhead(int id, double seconds, long pathHash, long clipKey)
    {
        SourceState? source;
        lock (_gate)
        {
            if (id is < 0 or >= CompositorProtocol.MaxSources || !_sources.TryGetValue(id, out source) || source.Failed)
                return;
        }

        if (pathHash != 0 && pathHash != source.PathHash)
            return;
        seconds = Math.Max(seconds, 0);
        if (source.Duration > 0)
            seconds = Math.Min(seconds, source.Duration);
        Ask(source, seconds + Fit(source, PlayAhead, AheadShare), DemandKind.PlayAhead, clipKey, keepFrom: seconds);
    }

    /// <summary>The play-ahead distance the producer hands across (file seconds past the shown frame).</summary>
    internal static double PlayAheadSeconds => PlayAhead;

    /// <summary>Starts lane threads for many concurrent videos (StreamScaling.Lanes); compositor thread.</summary>
    internal void EnsureLanes(int videos)
    {
        if (_stopping.WaitOne(0))
            return;
        var requested = Volatile.Read(ref _shared.Control.DecodeThreadsRequest);
        var singleQueue = _gpu.D3D12 is { } d3d12 && VideoDecodePolicy.SingleDecodeQueue(d3d12.VendorId);
        var wanted = Math.Min(StreamScaling.Lanes(_startLanes, videos, Environment.ProcessorCount, requested, _gpu.IsWarp, singleQueue), _laneBusySince.Length);
        lock (_gate)
        {
            while (_lanes.Count < wanted)
            {
                var lane = _lanes.Count;
                var thread = new Thread(() => RunLane(lane)) { Name = $"Decode lane {lane}", IsBackground = true, Priority = ThreadPriority.BelowNormal };
                thread.SetApartmentState(ApartmentState.MTA);
                _lanes.Add(thread);
                thread.Start();
            }
        }
    }

    /// <summary>
    /// Resolve's striping check for a layer it is about to ask frames for (compositor thread): true when a healthy lane owns it and has not
    /// missed for RemoteDecode.MissMs, so no local demand is made. Notes a handed-across exact frame as the lane's delivery.
    /// </summary>
    private bool SkipsLocal(long clipKey, LayerMemory? memory, CachedFrame? exact)
    {
        if (!_remote.TryGetValue(clipKey, out var lane))
        {
            if (memory is not null)
                memory.RemoteLane = -1;
            return false;
        }

        var now = Stopwatch.GetTimestamp();
        if (memory is null)
            return RemoteDecode.SkipsLocal(_exactOnly, lane, _healthyLanes, now, 0, now, Stopwatch.Frequency);
        if (memory.RemoteLane != lane)
            (memory.RemoteLane, memory.RemoteSince, memory.RemoteHit) = (lane, now, 0);
        if (exact is { CrossAdapter: true })
            memory.RemoteHit = now;
        var skips = RemoteDecode.SkipsLocal(_exactOnly, lane, _healthyLanes, memory.RemoteSince, memory.RemoteHit, now, Stopwatch.Frequency);
        if (skips)
            Interlocked.Increment(ref _remoteSkips);
        return skips;
    }

    // Each shown source's divisor: the finest its eligible layers need (any layer that may not downscale keeps it native); every source not
    // live (paused, exact, solo, 3D, switched off) goes back to native at once.
    private void PlanDivisors(in FrameSceneHeader header, ReadOnlySpan<GpuLayerDescriptor> layers, bool live, int videos)
    {
        Span<int> ids = stackalloc int[Math.Min(layers.Length, CompositorProtocol.MaxLayers)];
        Span<int> wanted = stackalloc int[ids.Length];
        var count = 0;
        if (!live)
        {
            _planned.Clear();
            lock (_gate)
                _planned.AddRange(_sources.Values);
            foreach (var source in _planned)
                Want(source, 1);
            _planned.Clear();
            return;
        }

        var zoom = (header.Flags & FrameSceneHeader.FlagLetterbox) != 0 && header.ViewScale > 0 ? header.ViewScale : 1;
        foreach (ref readonly var layer in layers)
        {
            if (layer.SourceKind != (int)GpuSourceKind.Media || (layer.Flags & GpuLayerDescriptor.FlagVisible) == 0)
                continue;
            SourceState? source;
            lock (_gate)
                _sources.TryGetValue(layer.SourceId, out source);
            if (source is null)
                continue;
            var at = ids[..count].IndexOf(layer.SourceId);
            if (at < 0 && count < ids.Length)
                (ids[count], wanted[count], at) = (layer.SourceId, 4, count++);
            if (at < 0)
                continue;
            var divisor = 1;
            if (TileDownscale.Eligible(layer, header.LoupeClipKey) && NativeSize(source) is var (width, height) and ( > 0, > 0))
            {
                var (boxWidth, boxHeight) = TileDownscale.ShownBox(layer, header.CanvasWidth, header.CanvasHeight, header.OutputWidth, header.OutputHeight, zoom);
                var (cropWidth, cropHeight) = layer.CropRight > 0 || layer.CropBottom > 0 ? (layer.CropRight - layer.CropLeft, layer.CropBottom - layer.CropTop) : (1f, 1f);
                divisor = TileDownscale.Divisor(true, false, videos, boxWidth, boxHeight, cropWidth, cropHeight, width, height, source.WantedDivisor);
            }

            wanted[at] = Math.Min(wanted[at], divisor);
        }

        for (var i = 0; i < count; i++)
        {
            SourceState? source;
            lock (_gate)
                _sources.TryGetValue(ids[i], out source);
            if (source is not null)
                Want(source, wanted[i]);
        }
    }

    // The source's native picture size: as cached (a lane's handed-across frames included), else its first decoder's.
    private (int Width, int Height) NativeSize(SourceState source)
    {
        var size = _cache.NativeSize(source.Serial);
        if (size.Width > 0 && size.Height > 0)
            return size;
        lock (_gate)
        {
            foreach (var decoder in source.Decoders)
            {
                if (decoder.Width > 0 && decoder.Height > 0)
                    return (decoder.Width, decoder.Height);
            }
        }

        return (0, 0);
    }

    // The only writer of both: a source's wanted divisor and the cache's finest for it always agree (both start at 1).
    private void Want(SourceState source, int divisor)
    {
        if (source.WantedDivisor == divisor)
            return;
        source.WantedDivisor = divisor;
        _ = _cache.SetFinest(source.Serial, divisor);
    }
}
