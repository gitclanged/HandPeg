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
/// </list>
/// </summary>
internal sealed class RenderCacheController : IDisposable
{
    private const int MaxTrackedFrames = 36_000; // 10 min @ 60 fps bounded sync per pass

    private static readonly ConditionalWeakTable<object, RenderCacheController> Controllers = [];

    private readonly MainViewModel _viewModel;
    private readonly UnifiedTimelineControl _surface;
    private readonly Dispatcher _dispatcher;
    private readonly long _sequenceId;
    private readonly List<RenderCacheSpan> _spanScratch = [];

    private TimelineDocument? _document;
    private IDisposable? _playbackLease;
    private int _repaintQueued;
    private long _lastTotalFrames;
    private double _lastFps = 30;
    private bool _syncing;
    private bool _disposed;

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
        Baker = new SmartRenderCacheBaker(Cache, Activity, bakeProvider ?? NoOpBakeProvider);

        Cache.StatusChanged += OnCacheStatusChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.TimelineChanged += OnTimelineChanged;
        HookDocument(_viewModel.Document);
        SyncPlaybackGate();
        SyncFromDocument(enqueueHeavy: false);
    }

    public SmartRenderCache Cache { get; }

    public RenderCacheActivityGate Activity { get; }

    public SmartRenderCacheBaker Baker { get; }

    public long SequenceId => _sequenceId;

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

        var doc = _viewModel.Document;
        if (!ReferenceEquals(doc, _document))
            HookDocument(doc);

        var fps = EffectiveFps(doc);
        var duration = doc.TotalDuration;
        var totalFrames = duration > 0 ? Math.Min((long)Math.Ceiling(duration * fps), MaxTrackedFrames) : 0;
        (_lastTotalFrames, _lastFps) = (totalFrames, fps);

        if (totalFrames <= 0)
        {
            _surface.RenderCacheSpans = null;
            return 0;
        }

        var (width, height) = EffectiveCanvasSize(doc);
        var frames = new (long FrameIndex, long ContentHash)[totalFrames];
        List<RenderCacheBakeJob>? heavy = enqueueHeavy && Cache.Settings.Enabled ? [] : null;
        var format = Cache.Settings.PreferredFormat;

        for (var f = 0L; f < totalFrames; f++)
        {
            var t = (f + 0.5) / fps;
            var hash = ComputeDocumentFrameHash(doc, t, width, height, format, out var isHeavy);
            frames[f] = (f, hash);
            if (heavy is not null && isHeavy)
                heavy.Add(new RenderCacheBakeJob(_sequenceId, f, hash, width, height, format));
        }

        var invalidated = Cache.UpdateSequenceFrames(_sequenceId, frames, pruneOrphanedTiles: pruneOrphaned);
        if (invalidated > 0)
            _ = Baker.InvalidateSequence(_sequenceId);

        if (heavy is { Count: > 0 })
        {
            var playheadFrame = Math.Clamp((long)Math.Floor(_viewModel.PositionMs / 1000.0 * fps), 0, totalFrames - 1);
            _ = Baker.EnqueueRange(_sequenceId, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(heavy), playheadFrame);
        }

        RefreshTimelineBar();
        return invalidated;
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
    /// Any edit to clip timing, source, transform, crop, opacity, transitions, effects, or sequence effects changes the
    /// hash of only the affected frames while leaving unedited frames unchanged.
    /// </summary>
    internal static long ComputeDocumentFrameHash(
        TimelineDocument doc,
        double seconds,
        int width,
        int height,
        RenderCacheTileFormat format,
        out bool heavyEffects)
    {
        heavyEffects = false;
        var hash = default(GpuHash)
            .Add("doc-render-cache-v1")
            .Add(width)
            .Add(height)
            .Add((int)format)
            .Add((int)doc.CanvasBackground)
            .Add(doc.CanvasBackgroundColor ?? "")
            .Add(doc.SequenceEffectsBypassed ? 1 : 0);

        if (!doc.SequenceEffectsBypassed && doc.SequenceEffects.Count > 0)
        {
            heavyEffects = true;
            HashEffects(ref hash, doc.SequenceEffects);
        }

        var visibleVideoLayers = 0;
        var tracks = doc.Tracks;
        for (var ti = 0; ti < tracks.Count; ti++)
        {
            var track = tracks[ti];
            if (track.IsHidden || track.Kind == TimelineTrackKind.Audio)
                continue;

            var clips = track.ClipsIntersecting(seconds, seconds + 1e-6);
            for (var ci = 0; ci < clips.Length; ci++)
            {
                var clip = clips[ci];
                if (clip.IsHidden || seconds < clip.Start || seconds >= clip.End)
                    continue;

                if (track.Kind == TimelineTrackKind.Video)
                    visibleVideoLayers++;
                else if (track.Kind == TimelineTrackKind.Adjustment)
                    heavyEffects = true;

                var mediaSeconds = clip.MediaOffset + (seconds - clip.Start) * clip.Speed;
                var quantizedMedia = (long)Math.Round(mediaSeconds * 100_000.0);
                var state = clip.State;

                hash = hash
                    .Add(track.TrackNumber)
                    .Add((int)track.Kind)
                    .Add(clip.Id.ToString("N"))
                    .Add((int)clip.ContentKind)
                    .Add(clip.SourcePath ?? "")
                    .Add(quantizedMedia)
                    .Add(BitConverter.DoubleToInt64Bits(clip.Speed))
                    .Add(BitConverter.DoubleToInt64Bits(clip.FadeInSeconds))
                    .Add(BitConverter.DoubleToInt64Bits(clip.FadeOutSeconds))
                    .Add((int)clip.FadeInStyle)
                    .Add((int)clip.FadeOutStyle)
                    .Add(BitConverter.DoubleToInt64Bits(clip.TransitionIn))
                    .Add(state.Opacity)
                    .Add(state.CornerRadius)
                    .Add(BitConverter.DoubleToInt64Bits(state.PositionX))
                    .Add(BitConverter.DoubleToInt64Bits(state.PositionY))
                    .Add(BitConverter.DoubleToInt64Bits(state.SizeWidth))
                    .Add(BitConverter.DoubleToInt64Bits(state.SizeHeight))
                    .Add(BitConverter.DoubleToInt64Bits(state.Rotation))
                    .Add(BitConverter.DoubleToInt64Bits(state.TiltX))
                    .Add(BitConverter.DoubleToInt64Bits(state.TiltY))
                    .Add(BitConverter.DoubleToInt64Bits(state.CropLeft))
                    .Add(BitConverter.DoubleToInt64Bits(state.CropRight))
                    .Add(BitConverter.DoubleToInt64Bits(state.CropTop))
                    .Add(BitConverter.DoubleToInt64Bits(state.CropBottom))
                    .Add(state.Feather ? state.FeatherRadius : 0)
                    .Add(state.Shadow ? 1 : 0)
                    .Add(state.ChromaKey ? 1 : 0)
                    .Add(state.CustomMask ? state.MaskPath : "")
                    .Add(state.TextContent)
                    .Add(state.EffectsBypassed ? 1 : 0);

                if (!state.EffectsBypassed && state.Effects is { Count: > 0 } fx)
                {
                    HashEffects(ref hash, fx);
                    for (var ei = 0; ei < fx.Count; ei++)
                    {
                        if (fx[ei].On)
                        {
                            heavyEffects = true;
                            break;
                        }
                    }
                }
            }
        }

        if (visibleVideoLayers >= 2)
            heavyEffects = true;

        return hash.Value == 0 ? 1L : hash.Value;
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
            _ = SyncFromDocument(enqueueHeavy: true);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnTimelineChanged()
    {
        if (_disposed || _syncing)
            return;
        _syncing = true;
        try
        {
            if (!ReferenceEquals(_viewModel.Document, _document))
                HookDocument(_viewModel.Document);
            _ = SyncFromDocument(enqueueHeavy: false);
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
        if (Interlocked.Exchange(ref _repaintQueued, 1) != 0)
            return;

        if (_dispatcher.CheckAccess())
        {
            Interlocked.Exchange(ref _repaintQueued, 0);
            RefreshTimelineBar();
        }
        else
        {
            _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                Interlocked.Exchange(ref _repaintQueued, 0);
                RefreshTimelineBar();
            });
        }
    }

    private static RenderCacheFrameData? NoOpBakeProvider(RenderCacheBakeJob job, CancellationToken cancellationToken) => null;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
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
