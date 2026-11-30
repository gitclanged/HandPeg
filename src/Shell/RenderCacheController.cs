using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using HandPegApp.Compositor.Cache;
using HandPegApp.Models;
using HandPegApp.Models.Effects;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;
using HandPegApp.Services.Gpu;
using HandPegApp.ViewModels;

namespace HandPegApp.Shell;

/// <summary>
/// Pass 6.1.1 join seam: coordinates <see cref="SmartRenderCache"/>, <see cref="RenderCacheActivityGate"/>, and
/// <see cref="SmartRenderCacheBaker"/> for a main window's active Sequence without adding any fields to
/// <c>MainWindow</c> or <c>MainViewModel</c>.
/// <list type="bullet">
/// <item>Subscribes to <see cref="TimelineDocument.Committed"/> to recompute per-frame content hashes, auto-invalidate
/// edited spans (preserving unedited cached spans), and cancel stale background bake jobs.</item>
/// <item>Observes playback (<see cref="MainViewModel.IsPlaying"/>) and <see cref="WorkScheduler.DecodeEnginePaused"/>
/// so background pre-baking yields immediately during playback, scrubbing, editing, or export.</item>
/// <item>Projects coalesced <see cref="RenderCacheSpan"/> segments onto <see cref="UnifiedTimelineControl.RenderCacheSpans"/>
/// with zero disk I/O on the UI thread.</item>
/// <item>v6.1.0 audit (21.5 s edit freeze, 1.7 s tab-switch hitch): an edit or tab switch only snapshots the clips on the UI thread
/// (O(clips)); the full-timeline frame-hash scan runs debounced on a pool thread, and is skipped outright (no scan, no baker) while no
/// real bake provider is wired and the cache holds no tiles.</item>
/// </list>
/// </summary>
internal sealed class RenderCacheController : IDisposable
{
    private const int MaxTrackedFrames = 36_000; // 10 min @ 60 fps bounded sync per pass
    private const int SyncDebounceMs = 120;

    private static readonly ConditionalWeakTable<object, RenderCacheController> Controllers = [];

    private readonly MainViewModel _viewModel;
    private readonly UnifiedTimelineControl _surface;
    private readonly Dispatcher _dispatcher;
    private readonly long _sequenceId;
    private readonly List<RenderCacheSpan> _spanScratch = [];

    private readonly bool _bakingWired;
    private readonly Lock _syncGate = new();

    private TimelineDocument? _document;
    private IDisposable? _playbackLease;
    private DispatcherTimer? _syncTimer;
    private Task _syncTask = Task.CompletedTask;
    private int _repaintQueued;
    private int _syncVersion;
    private int _fullScans;
    private long _lastTotalFrames;
    private double _lastFps = 30;
    private bool _pendingHeavy;
    private bool _trackingSkipped;
    private bool _syncing;
    private volatile bool _disposed;

    internal RenderCacheController(
        MainViewModel viewModel,
        UnifiedTimelineControl surface,
        SmartRenderCache? cache = null,
        RenderCacheActivityGate? activity = null,
        SmartRenderCacheBaker.FrameProvider? bakeProvider = null,
        long sequenceId = 1)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _surface = surface ?? throw new ArgumentNullException(nameof(surface));
        _dispatcher = surface.Dispatcher;
        _sequenceId = sequenceId != 0 ? sequenceId : 1;

        Cache = cache ?? new SmartRenderCache();
        Activity = activity ?? new RenderCacheActivityGate(respectWorkScheduler: true);
        _bakingWired = bakeProvider is not null;
        Baker = new SmartRenderCacheBaker(Cache, Activity, bakeProvider ?? NoOpBakeProvider);

        Cache.StatusChanged += OnCacheStatusChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.TimelineChanged += OnTimelineChanged;
        HookDocument(_viewModel.Document);
        SyncPlaybackGate();
        RequestSync(enqueueHeavy: false);
    }

    public SmartRenderCache Cache { get; }

    public RenderCacheActivityGate Activity { get; }

    public SmartRenderCacheBaker Baker { get; }

    public long SequenceId => _sequenceId;

    /// <summary>Full-timeline frame-hash scans run so far (goldens: none while there is nothing to track).</summary>
    internal int FullScans => Volatile.Read(ref _fullScans);

    /// <summary>True when the last sync request was skipped: no real bake provider and no tiles in the cache.</summary>
    internal bool TrackingSkipped => _trackingSkipped;

    /// <summary>True while a debounced sync waits for its timer.</summary>
    internal bool SyncPending => _syncTimer?.IsEnabled == true;

    /// <summary>Attaches one controller to <paramref name="window"/> after Frame 1 and disposes it cleanly on close.</summary>
    public static RenderCacheController Attach(Window window, MainViewModel viewModel, UnifiedTimelineControl surface)
    {
        return Controllers.GetValue(window, _ =>
        {
            var controller = new RenderCacheController(viewModel, surface);
            window.Closed += (_, _) => controller.Dispose();
            return controller;
        });
    }

    /// <summary>Returns an existing controller attached to <paramref name="window"/>, or null if not yet attached.</summary>
    public static RenderCacheController? TryGet(object window) =>
        Controllers.TryGetValue(window, out var controller) ? controller : null;

    /// <summary>
    /// Recomputes per-frame content hashes from the active <see cref="TimelineDocument"/>, invalidates edited spans in
    /// <see cref="Cache"/> and <see cref="Baker"/>, optionally queues heavy frames for idle pre-bake, and refreshes the
    /// timeline cache bar.
    /// </summary>
    public int SyncFromDocument(bool enqueueHeavy = true, bool pruneOrphaned = false)
    {
        if (_disposed)
            return 0;

        var snapshot = CaptureSnapshot();
        if (snapshot.TotalFrames <= 0)
        {
            _surface.RenderCacheSpans = null;
            return 0;
        }

        var version = Interlocked.Increment(ref _syncVersion);
        int invalidated;
        lock (_syncGate)
            invalidated = ApplySnapshot(snapshot, version, enqueueHeavy, pruneOrphaned);
        RefreshTimelineBar();
        return Math.Max(invalidated, 0);
    }

    /// <summary>Waits (tests, teardown) until a debounced sync has run and its background scan finished.</summary>
    internal bool FlushPendingSync(int timeoutMilliseconds = 10_000)
    {
        if (_syncTimer is { IsEnabled: true } timer)
        {
            timer.Stop();
            StartBackgroundSync();
        }

        return _syncTask.Wait(timeoutMilliseconds);
    }

    // ----- v6.1.0 audit: debounced, off-UI-thread timeline sync -----

    private bool ShouldTrack() => !_disposed && Cache.Settings.Enabled && (_bakingWired || Cache.HasActiveTiles);

    /// <summary>
    /// An edit, document swap (tab hot-swap) or cache change asks for a sync: O(1) on the UI thread. Nothing to track (no bake provider,
    /// no tiles) skips the scan and the baker entirely; otherwise a debounced snapshot is hashed on a pool thread.
    /// </summary>
    private void RequestSync(bool enqueueHeavy)
    {
        if (_disposed)
            return;
        if (!_dispatcher.CheckAccess())
        {
            _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, () => RequestSync(enqueueHeavy));
            return;
        }

        if (!ShouldTrack())
        {
            _trackingSkipped = true;
            _pendingHeavy = false;
            _syncTimer?.Stop();
            _ = Interlocked.Increment(ref _syncVersion); // a scan still running drops its result
            _lastTotalFrames = 0;
            if (_surface.RenderCacheSpans is not null)
                _surface.RenderCacheSpans = null;
            return;
        }

        _trackingSkipped = false;
        _pendingHeavy |= enqueueHeavy;
        if (_syncTimer is null)
        {
            _syncTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromMilliseconds(SyncDebounceMs) };
            _syncTimer.Tick += (_, _) =>
            {
                _syncTimer.Stop();
                StartBackgroundSync();
            };
        }

        _syncTimer.Stop();
        _syncTimer.Start();
    }

    private void StartBackgroundSync()
    {
        if (_disposed)
            return;

        var heavy = _pendingHeavy && _bakingWired;
        _pendingHeavy = false;
        var snapshot = CaptureSnapshot(); // UI thread, O(clips): the document is never read off the UI thread
        var version = Interlocked.Increment(ref _syncVersion);
        if (snapshot.TotalFrames <= 0)
        {
            _surface.RenderCacheSpans = null;
            return;
        }

        _syncTask = Task.Run(() =>
        {
            lock (_syncGate)
            {
                if (ApplySnapshot(snapshot, version, heavy, pruneOrphaned: false) < 0)
                    return;
            }

            QueueBarRefresh();
        });
    }

    private DocumentSnapshot CaptureSnapshot()
    {
        var doc = _viewModel.Document;
        if (!ReferenceEquals(doc, _document))
            HookDocument(doc);

        var fps = EffectiveFps(doc);
        var duration = doc.TotalDuration;
        var totalFrames = duration > 0 ? Math.Min((long)Math.Ceiling(duration * fps), MaxTrackedFrames) : 0;
        (_lastTotalFrames, _lastFps) = (totalFrames, fps);
        var (width, height) = EffectiveCanvasSize(doc);
        var playheadFrame = totalFrames > 0 ? Math.Clamp((long)Math.Floor(_viewModel.PositionMs / 1000.0 * fps), 0, totalFrames - 1) : 0;
        return DocumentSnapshot.Capture(doc, width, height, Cache.Settings.PreferredFormat, fps, totalFrames, playheadFrame);
    }

    /// <summary>
    /// Hashes every frame of <paramref name="snapshot"/> (any thread; caller holds <see cref="_syncGate"/>) and applies the result to the
    /// cache and baker. Returns the invalidated frame count, or -1 when a newer sync superseded this one (nothing applied).
    /// </summary>
    private int ApplySnapshot(DocumentSnapshot snapshot, int version, bool enqueueHeavy, bool pruneOrphaned)
    {
        var totalFrames = (int)snapshot.TotalFrames;
        var frames = System.Buffers.ArrayPool<(long FrameIndex, long ContentHash)>.Shared.Rent(totalFrames);
        // A no-op provider bakes nothing: never fill (and spin) the baker for it.
        var heavy = enqueueHeavy && _bakingWired && Cache.Settings.Enabled ? System.Buffers.ArrayPool<RenderCacheBakeJob>.Shared.Rent(totalFrames) : null;
        try
        {
            Interlocked.Increment(ref _fullScans);
            var heavyCount = snapshot.HashFrames(frames, heavy, _sequenceId, () => _disposed || Volatile.Read(ref _syncVersion) != version);
            if (heavyCount < 0 || _disposed || Volatile.Read(ref _syncVersion) != version)
                return -1;

            var invalidated = Cache.UpdateSequenceFrames(_sequenceId, frames.AsSpan(0, totalFrames), pruneOrphanedTiles: pruneOrphaned);
            if (invalidated > 0)
                _ = Baker.InvalidateSequence(_sequenceId);
            if (heavy is not null && heavyCount > 0)
                _ = Baker.EnqueueRange(_sequenceId, heavy.AsSpan(0, heavyCount), snapshot.PlayheadFrame);
            return invalidated;
        }
        finally
        {
            System.Buffers.ArrayPool<(long FrameIndex, long ContentHash)>.Shared.Return(frames);
            if (heavy is not null)
                System.Buffers.ArrayPool<RenderCacheBakeJob>.Shared.Return(heavy);
        }
    }

    // v6.1.0 audit: every repaint is coalesced onto the dispatcher at Background priority, never run inline (even on the UI thread).
    private void QueueBarRefresh()
    {
        if (_disposed || Interlocked.Exchange(ref _repaintQueued, 1) != 0)
            return;
        _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref _repaintQueued, 0);
            if (_trackingSkipped && ShouldTrack())
                RequestSync(enqueueHeavy: false); // the disk index landed with tiles: start tracking
            else
                RefreshTimelineBar();
        });
    }

    /// <summary>Refreshes <see cref="UnifiedTimelineControl.RenderCacheSpans"/> immediately on the UI thread.</summary>
    public void RefreshTimelineBar()
    {
        if (_disposed)
            return;

        if (_lastTotalFrames <= 0)
        {
            _surface.RenderCacheSpans = null;
            return;
        }

        Cache.QuerySpans(_sequenceId, 0, _lastTotalFrames, _lastFps, _spanScratch);
        _surface.RenderCacheSpans = _spanScratch.Count > 0 ? [.. _spanScratch] : null;
    }

    /// <summary>
    /// Computes a deterministic 64-bit content hash for frame time <paramref name="seconds"/> of <paramref name="doc"/>.
    /// Any edit to clip timing, source, transform, crop, opacity, transitions, effects (color curves included), title / caption text and
    /// style, filters, or sequence effects changes the hash of only the affected frames while leaving unedited frames unchanged.
    /// </summary>
    internal static long ComputeDocumentFrameHash(
        TimelineDocument doc,
        double seconds,
        int width,
        int height,
        RenderCacheTileFormat format,
        out bool heavyEffects) =>
        DocumentSnapshot.Capture(doc, width, height, format, fps: 30, totalFrames: 0, playheadFrame: 0).HashAt(seconds, out heavyEffects);

    private static double EffectiveFps(TimelineDocument doc) =>
        doc.FrameRate.IsValid ? doc.FrameRate.Fps : 30.0;

    private static (int Width, int Height) EffectiveCanvasSize(TimelineDocument doc) =>
        (doc.NaturalWidth > 0 ? doc.NaturalWidth : 1920, doc.NaturalHeight > 0 ? doc.NaturalHeight : 1080);

    private void HookDocument(TimelineDocument doc)
    {
        if (ReferenceEquals(_document, doc))
            return;
        if (_document is not null)
            _document.Committed -= OnDocumentCommitted;
        _document = doc;
        _document.Committed += OnDocumentCommitted;
    }

    private void OnDocumentCommitted(TimelineCommit commit)
    {
        if (_disposed || _syncing)
            return;
        _syncing = true;
        try
        {
            Activity.PulseActivity(RenderCacheBusyReason.Edit);
            RequestSync(enqueueHeavy: true);
        }
        finally
        {
            _syncing = false;
        }
    }

    // Internal: the goldens drive an edit / tab hot-swap through it directly (no string-named reflection).
    internal void OnTimelineChanged()
    {
        if (_disposed || _syncing)
            return;
        _syncing = true;
        try
        {
            if (!ReferenceEquals(_viewModel.Document, _document))
                HookDocument(_viewModel.Document);
            RequestSync(enqueueHeavy: false);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed)
            return;
        if (e.PropertyName == nameof(MainViewModel.IsPlaying))
            SyncPlaybackGate();
    }

    private void SyncPlaybackGate()
    {
        if (_viewModel.IsPlaying)
        {
            _playbackLease ??= Activity.EnterBusy(RenderCacheBusyReason.Playback);
        }
        else if (_playbackLease is { } lease)
        {
            _playbackLease = null;
            lease.Dispose();
        }
    }

    private void OnCacheStatusChanged(long sequenceId)
    {
        if (_disposed || (sequenceId != 0 && sequenceId != _sequenceId))
            return;
        QueueBarRefresh();
    }

    private static RenderCacheFrameData? NoOpBakeProvider(RenderCacheBakeJob job, CancellationToken cancellationToken) => null;

    // ----- v6.1.0 audit: unified document scene key (immutable snapshot, hashed off the UI thread) -----

    /// <summary>
    /// An immutable O(clips) snapshot of everything that changes a frame's pixels: per-clip render state is hashed ONCE on capture (transform,
    /// crop, opacity, fades, transitions, effects with their keyframes (color curves), filters and LUT, title / caption text and style,
    /// shadow, chroma key, masks, extension data), so the per-frame scan only mixes each active clip's state hash with its media and local time.
    /// </summary>
    private sealed class DocumentSnapshot
    {
        private readonly long _base;
        private readonly bool _sequenceHeavy;
        private readonly TrackSnapshot[] _tracks;

        private DocumentSnapshot(long baseHash, bool sequenceHeavy, TrackSnapshot[] tracks, int width, int height, RenderCacheTileFormat format,
            double fps, long totalFrames, long playheadFrame)
        {
            (_base, _sequenceHeavy, _tracks) = (baseHash, sequenceHeavy, tracks);
            (Width, Height, Format, Fps, TotalFrames, PlayheadFrame) = (width, height, format, fps, totalFrames, playheadFrame);
        }

        public int Width { get; }

        public int Height { get; }

        public RenderCacheTileFormat Format { get; }

        public double Fps { get; }

        public long TotalFrames { get; }

        public long PlayheadFrame { get; }

        private sealed record TrackSnapshot(long Hash, bool Video, bool Adjustment, ClipSnapshot[] Clips);

        private readonly record struct ClipSnapshot(double Start, double End, double MediaOffset, double Speed, long StateHash, bool HeavyEffects);

        public static DocumentSnapshot Capture(TimelineDocument doc, int width, int height, RenderCacheTileFormat format, double fps, long totalFrames,
            long playheadFrame)
        {
            var hash = default(GpuHash)
                .Add("doc-render-cache-v2")
                .Add(width)
                .Add(height)
                .Add((int)format)
                .Add((int)doc.CanvasBackground)
                .Add(doc.CanvasBackgroundColor ?? "")
                .Add(doc.SequenceEffectsBypassed ? 1 : 0);

            var sequenceHeavy = false;
            if (!doc.SequenceEffectsBypassed && doc.SequenceEffects.Count > 0)
            {
                sequenceHeavy = true;
                HashEffects(ref hash, doc.SequenceEffects);
            }

            var tracks = new List<TrackSnapshot>(doc.Tracks.Count);
            foreach (var track in doc.Tracks)
            {
                if (track.IsHidden || track.Kind == TimelineTrackKind.Audio)
                    continue;

                var clips = new List<ClipSnapshot>(track.Clips.Count);
                foreach (var clip in track.Clips)
                {
                    if (!clip.IsHidden && clip.End > clip.Start)
                        clips.Add(new ClipSnapshot(clip.Start, clip.End, clip.MediaOffset, clip.Speed, HashClip(clip, out var heavy), heavy));
                }

                if (clips.Count == 0)
                    continue;
                var sorted = clips.OrderBy(static c => c.Start).ToArray(); // stable: equal starts keep the track's own clip order
                var trackHash = default(GpuHash).Add(track.TrackNumber).Add((int)track.Kind).Add(track.CaptionsUnder);
                HashExtra(ref trackHash, track.Extra);
                tracks.Add(new TrackSnapshot(trackHash.Value, track.Kind == TimelineTrackKind.Video, track.Kind == TimelineTrackKind.Adjustment, sorted));
            }

            return new DocumentSnapshot(hash.Value, sequenceHeavy, [.. tracks], width, height, format, fps, totalFrames, playheadFrame);
        }

        /// <summary>One frame (the static API and goldens); the bulk scan below gives the same value for the same time.</summary>
        public long HashAt(double seconds, out bool heavyEffects)
        {
            var hash = new GpuHash().Add(_base);
            var heavy = _sequenceHeavy;
            var visibleVideoLayers = 0;
            foreach (var track in _tracks)
            {
                hash = hash.Add(track.Hash);
                foreach (var clip in track.Clips)
                {
                    if (seconds >= clip.Start && seconds < clip.End)
                        hash = MixClip(hash, track, clip, seconds, ref heavy, ref visibleVideoLayers);
                }
            }

            heavyEffects = heavy || visibleVideoLayers >= 2;
            return hash.Value == 0 ? 1L : hash.Value;
        }

        /// <summary>
        /// Hashes frames <c>[0, TotalFrames)</c> into <paramref name="frames"/> with one sweep per track (O(frames + clips)); heavy frames
        /// go to <paramref name="heavy"/> when given. Returns the heavy count, or -1 when <paramref name="cancelled"/> turned true.
        /// </summary>
        public int HashFrames((long FrameIndex, long ContentHash)[] frames, RenderCacheBakeJob[]? heavy, long sequenceId, Func<bool> cancelled)
        {
            var next = new int[_tracks.Length];
            var active = new List<int>[_tracks.Length];
            for (var i = 0; i < active.Length; i++)
                active[i] = [];

            var heavyCount = 0;
            for (var f = 0L; f < TotalFrames; f++)
            {
                if ((f & 4095) == 0 && cancelled())
                    return -1;

                var seconds = (f + 0.5) / Fps;
                var hash = new GpuHash().Add(_base);
                var isHeavy = _sequenceHeavy;
                var visibleVideoLayers = 0;
                for (var ti = 0; ti < _tracks.Length; ti++)
                {
                    var track = _tracks[ti];
                    var clips = track.Clips;
                    var live = active[ti];
                    while (next[ti] < clips.Length && clips[next[ti]].Start <= seconds)
                        live.Add(next[ti]++);
                    for (var li = live.Count - 1; li >= 0; li--)
                    {
                        if (clips[live[li]].End <= seconds)
                            live.RemoveAt(li);
                    }

                    hash = hash.Add(track.Hash);
                    live.Sort(); // the same (start-sorted) order HashAt walks
                    foreach (var ci in live)
                        hash = MixClip(hash, track, clips[ci], seconds, ref isHeavy, ref visibleVideoLayers);
                }

                var value = hash.Value == 0 ? 1L : hash.Value;
                frames[f] = (f, value);
                if (heavy is not null && (isHeavy || visibleVideoLayers >= 2))
                    heavy[heavyCount++] = new RenderCacheBakeJob(sequenceId, f, value, Width, Height, Format);
            }

            return heavyCount;
        }

        private static GpuHash MixClip(GpuHash hash, TrackSnapshot track, in ClipSnapshot clip, double seconds, ref bool heavy, ref int visibleVideoLayers)
        {
            if (track.Video)
                visibleVideoLayers++;
            else if (track.Adjustment)
                heavy = true;
            heavy |= clip.HeavyEffects;

            var mediaSeconds = clip.MediaOffset + (seconds - clip.Start) * clip.Speed;
            return hash
                .Add(clip.StateHash)
                .Add((long)Math.Round(mediaSeconds * 100_000.0))
                .Add((long)Math.Round((seconds - clip.Start) * 100_000.0)); // fades and keyframes run on clip-local time
        }

        private static long HashClip(TimelineClip clip, out bool heavyEffects)
        {
            var state = clip.State;
            var hash = default(GpuHash)
                .Add(clip.Id.ToString("N"))
                .Add((int)clip.ContentKind)
                .Add(clip.SourcePath ?? "")
                .Add(clip.Speed)
                .Add(clip.FadeInSeconds)
                .Add(clip.FadeOutSeconds)
                .Add((int)clip.FadeInStyle)
                .Add((int)clip.FadeOutStyle)
                .Add(clip.TransitionIn)
                .Add((int)state.Kind)
                .Add(state.ImagePath)
                .Add(state.Opacity)
                .Add(state.CornerRadius)
                .Add(state.SourceX).Add(state.SourceY).Add(state.SourceWidth).Add(state.SourceHeight)
                .Add(state.PositionX).Add(state.PositionY).Add(state.SizeWidth).Add(state.SizeHeight)
                .Add(state.Rotation).Add(state.TiltX).Add(state.TiltY).Add(state.AnchorX).Add(state.AnchorY)
                .Add(state.FlipHorizontal).Add(state.FlipVertical)
                .Add(state.CropLeft).Add(state.CropRight).Add(state.CropTop).Add(state.CropBottom)
                .Add(state.BlurFill ?? false)
                .Add(state.Feather ? state.FeatherRadius : 0)
                .Add(state.Shadow);
            if (state.Shadow)
                hash = hash.Add(state.ShadowOpacity).Add(state.ReadShadowDistance()).Add(state.ReadShadowAngle()).Add(state.ReadShadowSoftness())
                    .Add(state.ReadShadowColor());
            hash = hash.Add(state.ChromaKey);
            if (state.ChromaKey)
                hash = hash.Add(state.ChromaColor).Add(state.ChromaSimilarity).Add(state.ChromaBlend);
            hash = hash.Add(state.CustomMask);
            if (state.CustomMask)
                hash = hash.Add(state.MaskPath).Add(state.MaskFrame).Add(state.MaskGrow).Add(state.MaskInvert).Add(state.MaskShapes)
                    .Add(state.MaskOffsetX).Add(state.MaskOffsetY);

            // Titles and captions: their text AND style (a font, color or outline edit re-renders the frame).
            hash = hash
                .Add(state.TextContent)
                .Add(state.FontFamily)
                .Add(state.FontSize)
                .Add(state.FontColor)
                .Add(state.OutlineColor)
                .Add(state.OutlineThickness)
                // Color: the clip filters and LUT (curves ride in the effects below).
                .Add(state.FilterContrast).Add(state.FilterBrightness).Add(state.FilterSaturation).Add(state.FilterGamma).Add(state.FilterHue)
                .Add(state.FilterSharpen).Add(state.FilterBlur).Add(state.FilterDenoise).Add(state.FilterLut)
                .Add((int)(state.CrossfadeInCurve ?? default)).Add(state.CrossfadeInCurve.HasValue)
                .Add((int)(state.CrossfadeOutCurve ?? default)).Add(state.CrossfadeOutCurve.HasValue)
                .Add(state.EffectsBypassed);
            HashExtra(ref hash, state.Extra);

            heavyEffects = false;
            if (!state.EffectsBypassed && state.Effects is { Count: > 0 } fx)
            {
                HashEffects(ref hash, fx);
                for (var ei = 0; ei < fx.Count && !heavyEffects; ei++)
                    heavyEffects = fx[ei].On;
            }

            return hash.Value;
        }

        private static void HashExtra(ref GpuHash hash, Dictionary<string, JsonElement>? extra)
        {
            if (extra is not { Count: > 0 })
                return;
            foreach (var kv in extra.OrderBy(static p => p.Key, StringComparer.Ordinal))
                hash = hash.Add(kv.Key).Add(kv.Value.ValueKind == JsonValueKind.Undefined ? "" : kv.Value.GetRawText());
        }

        private static void HashEffects(ref GpuHash hash, IReadOnlyList<EffectState> effects)
        {
            hash = hash.Add(effects.Count);
            for (var i = 0; i < effects.Count; i++)
            {
                var e = effects[i];
                hash = hash.Add(e.Type).Add(e.On ? 1 : 0);
                if (e.Values is { Count: > 0 } values)
                {
                    foreach (var kv in values.OrderBy(static p => p.Key, StringComparer.Ordinal))
                        hash = hash.Add(kv.Key).Add(kv.Value.ValueKind == JsonValueKind.Undefined ? "" : kv.Value.GetRawText());
                }

                if (e.Keys is { Count: > 0 } keys)
                {
                    foreach (var kv in keys.OrderBy(static p => p.Key, StringComparer.Ordinal))
                    {
                        hash = hash.Add(kv.Key).Add(kv.Value.Count);
                        for (var k = 0; k < kv.Value.Count; k++)
                        {
                            var kf = kv.Value[k];
                            hash = hash.Add(BitConverter.DoubleToInt64Bits(kf.Time)).Add(BitConverter.DoubleToInt64Bits(kf.Value));
                        }
                    }
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _syncTimer?.Stop();
        _ = Interlocked.Increment(ref _syncVersion);
        Cache.StatusChanged -= OnCacheStatusChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.TimelineChanged -= OnTimelineChanged;
        if (_document is not null)
        {
            _document.Committed -= OnDocumentCommitted;
            _document = null;
        }

        _playbackLease?.Dispose();
        _playbackLease = null;
        Baker.Dispose();
        Activity.Dispose();
    }
}
