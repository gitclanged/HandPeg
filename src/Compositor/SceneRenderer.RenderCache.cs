using System.Buffers;
using System.Numerics;
using HandPegApp.Compositor.Cache;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Compositor.Storage;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.1.1 join seams: SmartRenderCache lookup/streaming + Dx12TransientHeap intermediate aliasing -----
internal sealed unsafe partial class SceneRenderer
{
    private const ulong RenderCacheGroupTag = 0x5243_3631; // "RC61"
    private const int MaxCachedGpuTiles = 4;

    private readonly List<GpuTexture> _layerTransients = [];
    private readonly Stack<GpuTexture> _transientWrapperPool = new();
    private readonly List<CachedGpuTile> _renderCacheTiles = [];
    private StreamedRenderTile? _pendingRenderTile;
    private long _renderCacheHits, _renderCacheMisses;

    private sealed class CachedGpuTile : IDisposable
    {
        public required long ContentHash { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required GpuTexture Texture { get; init; }
        public StreamedRenderTile? Streamed { get; init; }
        public long LastFrame { get; set; }

        public void Dispose()
        {
            if (Streamed is not null)
                Streamed.Dispose();
            else
                Texture.Dispose();
        }
    }

    /// <summary>Optional NVMe Smart Render Cache attached by the compositor worker (or tests).</summary>
    public SmartRenderCache? RenderCache { get; set; }

    /// <summary>Optional DirectStorage/CopyQueue streamer for zero-CPU VRAM tile loads (attached after Frame 1).</summary>
    internal Dx12Streamer? Streamer { get; set; }

    /// <summary>Cumulative Smart Render Cache hits and misses rendered by this <see cref="SceneRenderer"/>.</summary>
    public long RenderCacheHits => _renderCacheHits;

    public long RenderCacheMisses => _renderCacheMisses;

    /// <summary>Last frame's Smart Render Cache content hash (0 when ineligible or cache disabled).</summary>
    public long LastRenderCacheHash { get; private set; }

    /// <summary>True when the most recent <see cref="Render"/> call was satisfied directly from <see cref="RenderCache"/>.</summary>
    public bool LastFrameFromRenderCache { get; private set; }

    /// <summary>True while an asynchronous DirectStorage/CopyQueue render-cache tile stream is in flight.</summary>
    public bool RenderCacheStreaming => _pendingRenderTile is { State: StreamState.Pending };

    // ----- Dx12TransientHeap intermediate aliasing (graphics-queue per-frame render targets) -----

    /// <summary>
    /// Rents a per-frame RGBA16F intermediate target backed by <see cref="Dx12TransientHeap"/> (placed-resource aliasing)
    /// when safe on the graphics queue, falling back to <see cref="TexturePool"/> for async-compute overlap or non-RGBA16F formats.
    /// </summary>
    private GpuTexture RentIntermediate(int width, int height, uint format = DxgiFormat.R16G16B16A16Float, bool allowTransient = true)
    {
        width = Math.Clamp(width, 1, D3D12.MaxTexture2D);
        height = Math.Clamp(height, 1, D3D12.MaxTexture2D);
        if (allowTransient && _gpu.D3D12 is { } d3d12 && format == DxgiFormat.R16G16B16A16Float && _computeJoin == 0
            && !(_layerOverlaps && ComputeDecline(d3d12) == AsyncComputeDecline.Dependent))
        {
            var heap = d3d12.Transient;
            heap.BeginFrameIfNeeded();
            var placed = heap.Rent(width, height, format);
            var transient = _transientWrapperPool.Count > 0 ? _transientWrapperPool.Pop() : new GpuTexture();
            transient.BindTransient(heap, placed);
            _layerTransients.Add(transient);
            return transient;
        }

        return _gpu.Textures.Rent(width, height, format);
    }

    /// <summary>Returns an intermediate texture immediately to its <see cref="Dx12TransientHeap"/> or <see cref="TexturePool"/>.</summary>
    private void ReturnIntermediate(GpuTexture? texture)
    {
        if (texture is null)
            return;
        if (texture.IsTransient)
        {
            _layerTransients.Remove(texture);
            texture.ReturnTransient();
            _transientWrapperPool.Push(texture);
            return;
        }

        _gpu.Textures.Return(texture);
    }

    /// <summary>Returns every transient intermediate still held by the current layer so the next layer aliases its memory.</summary>
    private void ReturnAllIntermediates()
    {
        for (var i = _layerTransients.Count - 1; i >= 0; i--)
        {
            var texture = _layerTransients[i];
            texture.ReturnTransient();
            _transientWrapperPool.Push(texture);
        }

        _layerTransients.Clear();
    }

    /// <summary>Trims an oversized transient heap back to the VRAM-tier budget behind the graphics fence (between frames only).</summary>
    private void TrimTransientHeap()
    {
        if (_gpu.D3D12 is { } d3d12)
            _ = d3d12.Transient.TrimToBudget(Dx12TransientHeap.RecommendedBudgetBytes(d3d12.DedicatedVideoMemory, d3d12.Capabilities.UnifiedMemory));
    }

    // ----- SmartRenderCache lookup, streaming, and blit -----

    /// <summary>
    /// Polls any in-flight streamed render-cache tile; promotes landed tiles into the GPU LRU and returns true when a
    /// redraw can now hit VRAM.
    /// </summary>
    public bool PollRenderCacheStreams()
    {
        if (_pendingRenderTile is not { } pending || Streamer is not { } streamer)
            return false;

        streamer.Poll();
        switch (pending.State)
        {
            case StreamState.Pending:
                return false;
            case StreamState.Ready:
                _pendingRenderTile = null;
                if (pending.Texture is { } tex && _gpu.D3D12 is { } d3d12)
                {
                    pending.WaitOn(d3d12.Graphics);
                    StoreCachedTile(pending.ContentHash, pending.Header.Width, pending.Header.Height, new GpuTexture(tex), pending);
                    return true;
                }

                AbandonPendingTile(pending);
                return false;
            default:
                _pendingRenderTile = null;
                AbandonPendingTile(pending);
                return false;
        }
    }

    /// <summary>
    /// Attempts to satisfy the current scene directly from <see cref="RenderCache"/> (zero layer decode / effect shader
    /// execution). Returns false on miss, ineligible scene (raw/HDR/3D/loupe/scaled), or while an async tile stream is in flight.
    /// </summary>
    private bool TryRenderFromCache(
        in FrameSceneHeader header,
        ReadOnlySpan<GpuLayerDescriptor> layers,
        ReadOnlySpan<GpuLayerExtension> extensions,
        GpuTexture outputRtv,
        int outputWidth,
        int outputHeight,
        bool raw,
        float drawScale)
    {
        LastFrameFromRenderCache = false;
        LastRenderCacheHash = 0;

        if (RenderCache is not { Settings.Enabled: true } cache || raw || drawScale < 0.999f || header.ViewMode != 0
            || header.LoupeClipKey != 0 || layers.Length == 0 || Output != OutputTarget.Sdr)
            return false;

        var letterbox = (header.Flags & FrameSceneHeader.FlagLetterbox) != 0;
        var tileWidth = letterbox ? Math.Max(header.CanvasWidth, 1) : outputWidth;
        var tileHeight = letterbox ? Math.Max(header.CanvasHeight, 1) : outputHeight;
        const RenderCacheTileFormat format = RenderCacheTileFormat.Bgra8;

        var hash = SmartRenderCacheKey.ComputeFrameHash(
            header, layers, extensions, tileWidth, tileHeight, format,
            _resources.ContentHashOf, _resources.SourcePathHashOf);
        LastRenderCacheHash = hash;

        if (!cache.HasTile(hash, tileWidth, tileHeight, format, out _))
        {
            EvictCachedTile(hash);
            _renderCacheMisses++;
            return false;
        }

        // Check in-VRAM tile LRU first.
        var cached = FindCachedTile(hash, tileWidth, tileHeight);
        if (cached is null)
            cached = AcquireCachedTile(cache, hash, tileWidth, tileHeight, format, exact: (header.Flags & FrameSceneHeader.FlagExactFrames) != 0);

        if (cached is null)
        {
            _renderCacheMisses++;
            return false;
        }

        BlitCachedTile(header, cached.Texture, outputRtv, outputWidth, outputHeight, letterbox);
        _renderCacheHits++;
        LastFrameFromRenderCache = true;
        return true;
    }

    private CachedGpuTile? FindCachedTile(long contentHash, int width, int height)
    {
        for (var i = 0; i < _renderCacheTiles.Count; i++)
        {
            var entry = _renderCacheTiles[i];
            if (entry.ContentHash == contentHash && entry.Width == width && entry.Height == height)
            {
                entry.LastFrame = _frame;
                return entry;
            }
        }

        return null;
    }

    private CachedGpuTile? AcquireCachedTile(SmartRenderCache cache, long contentHash, int width, int height, RenderCacheTileFormat format, bool exact)
    {
        if (Streamer is { } streamer && streamer.Path != StreamPath.Pending && _gpu.D3D12 is { } d3d12)
        {
            // Reuse an already-pending stream for this exact hash, or start a new DirectStorage/CopyQueue request.
            StreamedRenderTile? tile = null;
            if (_pendingRenderTile is { } pending && pending.ContentHash == contentHash && pending.Header.Width == width && pending.Header.Height == height)
            {
                tile = pending;
            }
            else
            {
                if (_pendingRenderTile is { } old)
                {
                    // v6.1.0 audit (seek/cancel UAF): never fence-retire the old tile on the graphics queue while DirectStorage or the copy
                    // queue may still write it; the streamer keeps it until its transfer fence passes.
                    streamer.CancelRenderTiles(RenderCacheGroupTag);
                    _pendingRenderTile = null;
                    AbandonPendingTile(old);
                }

                tile = streamer.RequestRenderTile(cache, contentHash, width, height, format, RenderCacheGroupTag);
                _pendingRenderTile = tile;
            }

            if (tile is null)
                return null;

            var waitMs = exact ? 2000 : !_playing ? 8 : 0;
            var ready = waitMs > 0 ? streamer.WaitForTile(tile, waitMs) : PollSingleTile(streamer, tile);
            if (ready && tile.Texture is { } tex)
            {
                _pendingRenderTile = null;
                tile.WaitOn(d3d12.Graphics);
                return StoreCachedTile(contentHash, width, height, new GpuTexture(tex), tile);
            }

            if (tile.State is StreamState.Failed or StreamState.Stale)
            {
                _pendingRenderTile = null;
                AbandonPendingTile(tile);
            }

            return null;
        }

        // Direct fallback when no streamer is active yet (e.g. Frame 1 or standalone renderer tests).
        var tightBytes = width * height * 4;
        var buffer = ArrayPool<byte>.Shared.Rent(tightBytes);
        try
        {
            if (!cache.TryReadTile(contentHash, width, height, format, buffer.AsSpan(0, tightBytes), out _))
                return null;
            var texture = _gpu.CreateTexture(width, height, DxgiFormat.B8G8R8A8Unorm, renderTarget: false);
            try
            {
                GpuFrame.Upload(_gpu, texture, 0, buffer.AsSpan(0, tightBytes), width * 4, width * 4, height);
            }
            catch
            {
                texture.Retire();
                throw;
            }

            return StoreCachedTile(contentHash, width, height, texture, streamed: null);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// v6.1.0 audit (pending-tile UAF on seek/cancel): gives up a tile the renderer no longer wants. While its transfer is outstanding the
    /// <see cref="Dx12Streamer"/> owns it (quarantined until ITS transfer fence passes, <see cref="Dx12Streamer.AbandonRenderTile"/>); only a
    /// Ready tile (transfer complete, handed over) is fence-retired here. A Stale or Failed tile was already released by the streamer.
    /// </summary>
    private void AbandonPendingTile(StreamedRenderTile tile)
    {
        if (Streamer is { } streamer && streamer.AbandonRenderTile(tile))
            return;
        if (tile.State == StreamState.Ready)
            GpuFrame.Retire(_gpu, tile);
    }

    private static bool PollSingleTile(Dx12Streamer streamer, StreamedRenderTile tile)
    {
        streamer.Poll();
        return tile.State == StreamState.Ready;
    }

    private CachedGpuTile StoreCachedTile(long contentHash, int width, int height, GpuTexture texture, StreamedRenderTile? streamed)
    {
        EvictCachedTile(contentHash);
        while (_renderCacheTiles.Count >= MaxCachedGpuTiles)
        {
            var oldest = 0;
            for (var i = 1; i < _renderCacheTiles.Count; i++)
            {
                if (_renderCacheTiles[i].LastFrame < _renderCacheTiles[oldest].LastFrame)
                    oldest = i;
            }

            GpuFrame.Retire(_gpu, _renderCacheTiles[oldest]);
            _renderCacheTiles.RemoveAt(oldest);
        }

        var entry = new CachedGpuTile
        {
            ContentHash = contentHash,
            Width = width,
            Height = height,
            Texture = texture,
            Streamed = streamed,
            LastFrame = _frame,
        };
        _renderCacheTiles.Add(entry);
        return entry;
    }

    private void EvictCachedTile(long contentHash)
    {
        for (var i = _renderCacheTiles.Count - 1; i >= 0; i--)
        {
            if (_renderCacheTiles[i].ContentHash != contentHash)
                continue;
            GpuFrame.Retire(_gpu, _renderCacheTiles[i]);
            _renderCacheTiles.RemoveAt(i);
        }
    }

    private void BlitCachedTile(in FrameSceneHeader header, GpuTexture tile, GpuTexture outputRtv, int outputWidth, int outputHeight, bool letterbox)
    {
        _outWidth = outputWidth;
        _outHeight = outputHeight;
        _letterbox = letterbox;
        _time = header.PlayheadSeconds;

        var timing = (header.Flags & FrameSceneHeader.FlagTimePasses) != 0;
        _timer.BeginFrame(timing, waits: (header.Flags & FrameSceneHeader.FlagWaitForTimings) != 0);
        _timer.Begin(0);

        var constants = default(PassConstants);
        constants.WholeUv();
        constants.Params4 = new Vector4(1, 1, 0, (float)_time);

        if (letterbox)
        {
            GpuFrame.Clear(_gpu, outputRtv, 0, 0, 0, 1);
            var (ox, oy, scale) = Letterbox(header, outputWidth, outputHeight);
            var w = Math.Max(header.CanvasWidth, 1) * scale;
            var h = Math.Max(header.CanvasHeight, 1) * scale;
            _frameRect = (ox, oy, w, h);
            constants.Transform = Matrix4.Box(ox, oy, w, h, 0, 0.5f, 0.5f, outputWidth, outputHeight);
            Quad("PSCopy", tile, outputRtv, ref constants, blend: false);
        }
        else
        {
            Draw("PSCopy", tile, outputRtv, outputWidth, outputHeight, ref constants, blend: false);
        }

        _finalTarget = null;
        _timer.End();
        _gpu.Textures.EndFrame();
        _gpu.D3D12?.Transient.EndFrameIfUsed();
        _timer.EndFrame();
    }

    /// <summary>
    /// Fence-retires all VRAM render-cache tiles and cancels any pending tile stream (trim / dispose); a pending tile still transferring
    /// stays with the streamer until its transfer fence passes (<see cref="AbandonPendingTile"/>).
    /// </summary>
    public void ReleaseRenderCacheTextures()
    {
        if (_pendingRenderTile is { } pending)
        {
            Streamer?.CancelRenderTiles(RenderCacheGroupTag);
            _pendingRenderTile = null;
            AbandonPendingTile(pending);
        }

        for (var i = 0; i < _renderCacheTiles.Count; i++)
            GpuFrame.Retire(_gpu, _renderCacheTiles[i]);
        _renderCacheTiles.Clear();
    }
}
