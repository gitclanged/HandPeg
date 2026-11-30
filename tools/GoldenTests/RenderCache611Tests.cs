using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using HandPegApp;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Cache;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Compositor.Storage;
using HandPegApp.Models;
using HandPegApp.Models.Effects;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;
using HandPegApp.Services.Gpu;
using HandPegApp.Shell;
using HandPegApp.ViewModels;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.1.1 Core (DirectStorage GPU GDeflate Smart Render Cache &amp; Post-6.0 DX12 Turbo Seams):
/// GDeflate render-cache tile round-trip + DirectStorage/CopyQueue VRAM streaming + direct GpuExport reuse;
/// content-hash auto-invalidation on clip/effect edits + timeline-bar span queries + disk-budget LRU eviction;
/// strictly low-priority idle-gated background baker yielding immediately on playback/scrub/edit tokens;
/// 64 MB CREATE_NOT_ZEROED placed heap pages in TexturePool with deterministic empty-page release;
/// Dx12TransientHeap ping-pong/Kawase/bucket aliasing cutting transient VRAM 40-60%+ on 4 GB cards;
/// same-LUID pure-D3D12 DXGI surface sharing in ExportLoopbackPreview + GPU strip-atlas single-readback helper.
/// </summary>
public static unsafe class RenderCache611Tests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("render-cache-611-gdeflate-roundtrip",
            "# Smart Render Cache (Pass 6.1.1): D3D12 copyable-footprint GDeflate round-trip (BGRA8 & NV12), CRC32 corruption eviction, DirectStorage VRAM tile streaming, and direct GpuExport tile reuse.",
            GDeflateRoundTrip);
        yield return GoldenKit.Case("render-cache-611-invalidation-and-lru",
            "# Smart Render Cache (Pass 6.1.1): content-hash auto-invalidation on clip/effect edits, coalesced timeline-bar span status queries, configurable directory, and deterministic disk-budget LRU eviction.",
            InvalidationAndLru);
        yield return GoldenKit.Case("render-cache-611-baker-idle-yield",
            "# Smart Render Cache Baker (Pass 6.1.1): strictly low-priority idle-gated background baking yields immediately on active playback/scrub/edit busy tokens and drops superseded generations.",
            BakerIdleYield);
        yield return GoldenKit.Case("dx12-turbo-611-texture-pool-pages",
            "# DX12 Turbo TexturePool (Pass 6.1.1): 64 MB CREATE_NOT_ZEROED placed heap pages, steady-frame reuse, deterministic empty-page release on retirement, and oversized committed fallback.",
            TexturePoolPages);
        yield return GoldenKit.Case("dx12-turbo-611-transient-aliasing",
            "# DX12 Turbo Dx12TransientHeap (Pass 6.1.1): layer/effect ping-pong, Dual-Kawase pyramid, bucketed regions, scoped leases, 40-60%+ transient VRAM savings on 4 GB tier, and fence-safe TrimToBudget.",
            TransientAliasing);
        yield return GoldenKit.Case("render-cache-611-pending-tile-abandon",
            "# v6.1.0 audit (GPU 2/2): a cancelled pending render-cache tile stays owned by Dx12Streamer until its transfer fence passes (never graphics-fence retired while CopyQueue/DirectStorage writes it).",
            PendingTileAbandon);
        yield return GoldenKit.Case("render-cache-611-batched-status-and-sync",
            "# v6.1.0 audit (GPU 2/2): batched bake-state updates raise StatusChanged once, the disk index loads off-thread, the timeline sync is skipped/debounced off the UI thread, and the document key covers titles, filters and curves.",
            BatchedStatusAndSync);
        yield return GoldenKit.Case("dx12-turbo-611-loopback-and-strip-atlas",
            "# DX12 Turbo Loopback & Strip Atlas (Pass 6.1.1): same-LUID pure-D3D12 DXGI surface sharing policy & IMFDXGIBuffer wrap, plus GPU strip-atlas CSStripAtlasBlit single-readback helper.",
            LoopbackAndStripAtlas);
    }

    private static string TempFolder(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"HandPeg.Golden.611.{tag}.{Environment.ProcessId}.{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static Dx12Device WarpDevice(long transientBytes = 32L << 20) => Dx12Device.Create(new Dx12DeviceOptions
    {
        ForceWarp = true,
        AllowWarp = true,
        TransientHeapBytes = transientBytes,
        PipelineCacheFolder = Path.Combine(Path.GetTempPath(), "HandPeg.Golden.611.Pso", Environment.ProcessId.ToString(CultureInfo.InvariantCulture)),
    });

    // Structured compressible test pattern (smooth horizontal gradient + periodic bands so GDeflate compresses well).
    private static byte[] MakeBgraFrame(int width, int height, byte seed)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                pixels[i] = (byte)((x / 4 + seed) & 0xFF);
                pixels[i + 1] = (byte)((y / 4 + seed * 3) & 0xFF);
                pixels[i + 2] = (byte)(((x + y) / 8 + seed * 5) & 0xFF);
                pixels[i + 3] = 255;
            }
        }

        return pixels;
    }

    private static byte[] MakeNv12Frame(int width, int height, byte seed)
    {
        var lumaBytes = width * height;
        var chromaRows = (height + 1) / 2;
        var chromaRowBytes = ((width + 1) / 2) * 2;
        var bytes = new byte[lumaBytes + chromaRows * chromaRowBytes];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
                bytes[y * width + x] = (byte)(((x / 8 + y / 8 + seed) * 7) & 0xFF);
        }

        for (var y = 0; y < chromaRows; y++)
        {
            for (var x = 0; x < chromaRowBytes; x += 2)
            {
                var at = lumaBytes + y * chromaRowBytes + x;
                bytes[at] = (byte)(96 + ((x / 4 + seed) & 0x3F));
                bytes[at + 1] = (byte)(128 + ((y / 4 + seed) & 0x3F));
            }
        }

        return bytes;
    }

    // ----- 1. render-cache-611-gdeflate-roundtrip -----

    private static void GDeflateRoundTrip(Action<bool, string> expect)
    {
        var dir = TempFolder("roundtrip");
        try
        {
            var settings = new RenderCacheSettings { CacheDirectory = dir, DiskBudgetBytes = 64L << 20, UseGDeflate = true }.Validate();
            expect(settings.CompressionLevel == DStorage.CompressFastest && settings.ResolveDirectory().Equals(Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase)
                   && RenderCacheSettings.DxgiFormatOf(RenderCacheTileFormat.Bgra8) == Dxgi12Format.B8G8R8A8Unorm
                   && RenderCacheSettings.DxgiFormatOf(RenderCacheTileFormat.Rgba16F) == Dxgi12Format.R16G16B16A16Float
                   && RenderCacheSettings.DxgiFormatOf(RenderCacheTileFormat.Nv12) == Dxgi12Format.Nv12
                   && RenderCacheSettings.DxgiFormatOf(RenderCacheTileFormat.P010) == Dxgi12Format.P010,
                "RenderCacheSettings defaults to CompressFastest GDeflate, resolves custom directories, and maps all 4 DXGI tile formats");

            var cache = new SmartRenderCache(settings);

            // BGRA8 round-trip with non-256-aligned width (100 x 64) to exercise 256-byte row-pitch padding.
            const int bgraW = 100, bgraH = 64;
            var bgraSrc = MakeBgraFrame(bgraW, bgraH, seed: 11);
            var bgraHash = 0x1122_3344_5566_7788L;
            var wroteBgra = cache.TryWriteTile(bgraHash, bgraW, bgraH, RenderCacheTileFormat.Bgra8, bgraSrc, out var bgraHeader, sequenceId: 1, frameIndex: 0);
            var bgraDst = new byte[bgraSrc.Length];
            var readBgra = cache.TryReadTile(bgraHash, bgraW, bgraH, RenderCacheTileFormat.Bgra8, bgraDst, out var bgraReadHeader);
            var gdeflateChecked = !cache.CodecAvailable || (bgraHeader.IsCompressed && bgraHeader.StoredBytes < bgraHeader.PayloadBytes);
            expect(wroteBgra && readBgra && bgraHeader.RowPitch == 512 && bgraReadHeader.PayloadCrc32 != 0
                   && bgraSrc.AsSpan().SequenceEqual(bgraDst) && gdeflateChecked,
                "BGRA8 tile packs to 256B-aligned D3D12 footprint, compresses with GDeflate when codec is present, and round-trips bit-exact");

            // Planar NV12 round-trip (192 x 128) exercising 512B-aligned chroma plane offset.
            const int nv12W = 192, nv12H = 128;
            var nv12Src = MakeNv12Frame(nv12W, nv12H, seed: 29);
            var nv12Hash = 0x2233_4455_6677_8899L;
            var wroteNv12 = cache.TryWriteTile(nv12Hash, nv12W, nv12H, RenderCacheTileFormat.Nv12, nv12Src, out var nv12Header, sequenceId: 1, frameIndex: 1);
            var nv12Dst = new byte[nv12Src.Length];
            var readNv12 = cache.TryReadTile(nv12Hash, nv12W, nv12H, RenderCacheTileFormat.Nv12, nv12Dst, out _);
            expect(wroteNv12 && readNv12 && nv12Header.IsPlanar && nv12Header.RowPitch == 256 && nv12Header.ChromaOffset % 512 == 0
                   && nv12Header.ChromaRowPitch == 256 && nv12Src.AsSpan().SequenceEqual(nv12Dst),
                "planar NV12 tile aligns Y rows to 256B and UV plane to 512B and round-trips bit-exact");

            // Direct GpuExport tile reuse API (hit, bytes reused, miss).
            var exportHitBuf = new byte[nv12Src.Length];
            var hit = cache.TryReadExportFrame(nv12Hash, nv12W, nv12H, RenderCacheTileFormat.Nv12, exportHitBuf, out _);
            var miss = cache.TryReadExportFrame(0x5555_6666L, nv12W, nv12H, RenderCacheTileFormat.Nv12, exportHitBuf, out _);
            var stats = cache.ExportStats;
            expect(hit && !miss && nv12Src.AsSpan().SequenceEqual(exportHitBuf) && stats.Hits == 1 && stats.Misses == 1 && stats.BytesReused == nv12Src.Length,
                "direct GpuExport tile reuse returns exact cached frame bytes and tracks hits, misses, and bytes saved");

            // GpuExport.TryReuseExportTile end-to-end with a real GpuScenePlan + GpuResourceBroker.
            var state = new SequenceExportState
            {
                Timeline = new TimelineDocument(),
                SourceFrameRate = 30,
                RequestedSize = (128, 64),
                OutputSize = (128, 64),
                CaptionLayer = new Layer { Kind = LayerKind.Captions },
            };
            using var broker = new GpuResourceBroker(client: null, bakeOnCallingThread: true) { RenderCache = cache };
            var plan = GpuScenePlan.Create(state, broker);
            var hdr = default(FrameSceneHeader);
            var layerBuf = new GpuLayerDescriptor[CompositorProtocol.MaxLayers];
            var extBuf = new GpuLayerExtension[CompositorProtocol.MaxLayers];
            var active = plan.Evaluate(GpuExport.FrameHair, ref hdr, layerBuf, extBuf);
            (hdr.OutputWidth, hdr.OutputHeight) = (128, 64);
            var planHash = broker.ComputeRenderTileHash(hdr, layerBuf.AsSpan(0, active), extBuf.AsSpan(0, active), 128, 64, RenderCacheTileFormat.Bgra8);
            var planPixels = MakeBgraFrame(128, 64, seed: 73);
            var wrotePlan = cache.TryWriteTile(planHash, 128, 64, RenderCacheTileFormat.Bgra8, planPixels, out _);
            var exportPlanOut = new byte[planPixels.Length];
            var reusedPlan = GpuExport.TryReuseExportTile(cache, plan, broker, GpuExport.FrameHair, 128, 64, RenderCacheTileFormat.Bgra8, null, exportPlanOut, out var reusedHash, out _);
            expect(wrotePlan && reusedPlan && reusedHash == planHash && planPixels.AsSpan().SequenceEqual(exportPlanOut),
                "GpuExport.TryReuseExportTile resolves GpuScenePlan + GpuResourceBroker content hash and reuses the cached tile directly");

            // DirectStorage / CopyQueue VRAM streaming round-trip on D3D12 WARP + GPU->CPU verification.
            using (var gpu = WarpDevice())
            using (var streamer = new Dx12Streamer(gpu))
            {
                streamer.StartAfterFirstFrame().GetAwaiter().GetResult();
                var bgraTile = streamer.RequestRenderTile(cache, bgraHash, bgraW, bgraH, RenderCacheTileFormat.Bgra8, groupTag: 7);
                var nv12Tile = streamer.RequestRenderTile(cache, nv12Hash, nv12W, nv12H, RenderCacheTileFormat.Nv12, groupTag: 7);
                var bgraReady = bgraTile is not null && streamer.WaitForTile(bgraTile, 5000);
                var nv12Ready = nv12Tile is not null && streamer.WaitForTile(nv12Tile, 5000);

                var vramExact = false;
                if (bgraReady && bgraTile!.Texture is { } tex)
                {
                    var got = ReadBackTextureBgra(gpu, tex, bgraTile);
                    vramExact = bgraSrc.AsSpan().SequenceEqual(got);
                }

                var nv12Views = nv12Ready && nv12Tile!.Srv != uint.MaxValue && nv12Tile.ChromaSrv != uint.MaxValue;
                streamer.CancelRenderTiles(groupTag: 7);
                var cancelledStale = bgraTile is not null && !streamer.IsTileCurrent(bgraTile);
                bgraTile?.Dispose();
                nv12Tile?.Dispose();
                var streamerOk = bgraReady && nv12Ready && vramExact && nv12Views && cancelledStale
                                 && (streamer.RenderTilesStreamedDirect + streamer.RenderTilesStreamedCopy >= 2);
                expect(streamerOk,
                    "Dx12Streamer streams cached GDeflate BGRA8 and planar NV12 tiles into VRAM with bit-exact pixels, dual Y/UV SRVs, and tag cancellation");
            }

            // CRC32 corruption detection: corrupting interior payload bytes auto-invalidates and evicts the damaged tile.
            var tilePath = cache.PathOf(bgraHash);
            var existsBefore = File.Exists(tilePath);
            if (existsBefore)
            {
                var corruptBytes = File.ReadAllBytes(tilePath);
                var payloadLen = corruptBytes.Length - RenderCacheTile.HeaderBytes;
                corruptBytes[RenderCacheTile.HeaderBytes + Math.Min(4, payloadLen - 1)] ^= 0xFF;
                corruptBytes[RenderCacheTile.HeaderBytes + payloadLen / 2] ^= 0xFF;
                File.WriteAllBytes(tilePath, corruptBytes);
            }

            var readCorrupt = cache.TryReadTile(bgraHash, bgraW, bgraH, RenderCacheTileFormat.Bgra8, bgraDst, out _);
            var existsAfter = File.Exists(tilePath);
            expect(existsBefore && !readCorrupt && !existsAfter,
                "corrupted tile payload fails CRC32/codec check and is auto-evicted from disk");
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    private static byte[] ReadBackTextureBgra(Dx12Device gpu, Dx12Texture texture, StreamedRenderTile tile)
    {
        using var list = Dx12CommandList.Create(gpu, gpu.Graphics, "golden readback tile");
        var (footprint, total) = texture.Footprint();
        Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(total), D3D12.StateCopyDest, null, out var readback), "readback");
        try
        {
            tile.WaitOn(gpu.Graphics);
            list.Begin();
            texture.Use(list, Dx12Usage.CopySource);
            texture.CopyTo(list, readback);
            texture.Use(list, Dx12Usage.Common);
            var done = list.Submit();
            if (!gpu.Graphics.Fence.Wait(done, 5000))
                throw new TimeoutException("Tile readback timed out.");

            var outBytes = new byte[texture.Width * texture.Height * 4];
            GpuFrame.CopyOut(readback, footprint, outBytes, texture.Width * 4, texture.Width * 4, texture.Height);
            return outBytes;
        }
        finally
        {
            Com.Release(ref readback);
        }
    }

    // ----- 2. render-cache-611-invalidation-and-lru -----

    private static void InvalidationAndLru(Action<bool, string> expect)
    {
        var dirA = TempFolder("lruA");
        var dirB = TempFolder("lruB");
        try
        {
            // Content-hash sensitivity & invariance checks.
            var header = new FrameSceneHeader { CanvasWidth = 1920, CanvasHeight = 1080, ActiveLayerCount = 1, ViewMode = 0, Flags = FrameSceneHeader.FlagLetterbox };
            var layers = new GpuLayerDescriptor[1];
            layers[0] = new GpuLayerDescriptor
            {
                ClipKey = 42,
                SourceKind = (int)GpuSourceKind.Media,
                SourceId = 1,
                SourcePathHash = 0x1001,
                MediaSeconds = 1.5,
                CropRight = 1,
                CropBottom = 1,
                X = 0,
                Y = 0,
                Width = 1920,
                Height = 1080,
                AnchorX = 0.5f,
                AnchorY = 0.5f,
                Opacity = 1,
                MaskResourceId = 2,
                LutResourceId = -1,
                CurveResourceId = -1,
                StillResourceId = -1,
                Flags = GpuLayerDescriptor.FlagVisible,
                EffectCount = 1,
            };
            layers[0].Effects[0] = new GpuEffectPacket { Slot = GpuShaderSlot.HalationGlow, P0 = 0.5f, P1 = 0.8f, P7 = 1f };

            long ResHash(int id) => id == 2 ? 0xABCD_0001L : 0L;
            var hBase = SmartRenderCacheKey.ComputeFrameHash(header, layers, default, 1920, 1080, RenderCacheTileFormat.Bgra8, ResHash);

            // Volatile UI flags (selection highlight, playback/scrub/loopback/export flags, source slot index) must NOT invalidate cache.
            var headerUi = header with { IsPlaying = 1, ViewScale = 2.5f, ViewPanX = 0.3f, Flags = FrameSceneHeader.FlagExport | FrameSceneHeader.FlagReadback | FrameSceneHeader.FlagScrubbing };
            var layersUi = (GpuLayerDescriptor[])layers.Clone();
            layersUi[0].SourceId = 9;
            layersUi[0].Flags |= GpuLayerDescriptor.FlagSelected | GpuLayerDescriptor.FlagSelectedTrack;
            var hUi = SmartRenderCacheKey.ComputeFrameHash(headerUi, layersUi, default, 1920, 1080, RenderCacheTileFormat.Bgra8, ResHash);
            expect(hBase != 0 && hBase == hUi,
                "volatile preview/export/selection flags and slot indices keep the exact same content hash (preview & export share tiles)");

            // Clip edit (position), effect parameter edit, resource content edit, and format change must ALL invalidate hash.
            var layersMoved = (GpuLayerDescriptor[])layers.Clone();
            layersMoved[0].X = 12.5f;
            var hMoved = SmartRenderCacheKey.ComputeFrameHash(header, layersMoved, default, 1920, 1080, RenderCacheTileFormat.Bgra8, ResHash);

            var layersFx = (GpuLayerDescriptor[])layers.Clone();
            layersFx[0].Effects[0] = layersFx[0].Effects[0] with { P0 = 0.65f };
            var hFx = SmartRenderCacheKey.ComputeFrameHash(header, layersFx, default, 1920, 1080, RenderCacheTileFormat.Bgra8, ResHash);

            var hMaskChanged = SmartRenderCacheKey.ComputeFrameHash(header, layers, default, 1920, 1080, RenderCacheTileFormat.Bgra8, id => id == 2 ? 0xABCD_0002L : 0L);
            var hFormatChanged = SmartRenderCacheKey.ComputeFrameHash(header, layers, default, 1920, 1080, RenderCacheTileFormat.Nv12, ResHash);
            expect(hMoved != hBase && hFx != hBase && hMaskChanged != hBase && hFormatChanged != hBase
                   && new[] { hBase, hMoved, hFx, hMaskChanged, hFormatChanged }.Distinct().Count() == 5,
                "clip transform edits, effect parameter edits, mask/resource changes, and format changes each produce a distinct content hash");

            // Timeline span status query & auto-invalidation on partial clip edit.
            const long seqId = 1001;
            var cache = new SmartRenderCache(new RenderCacheSettings { CacheDirectory = dirA, DiskBudgetBytes = 64L << 20, UseGDeflate = false });
            var tiny = MakeBgraFrame(32, 32, seed: 3);
            var initialFrames = new (long Frame, long Hash)[12];
            for (var f = 0; f < 12; f++)
            {
                var fh = 0x1000L + f;
                initialFrames[f] = (f, fh);
                cache.TryWriteTile(fh, 32, 32, RenderCacheTileFormat.Bgra8, tiny, out _, seqId, f);
            }

            cache.UpdateSequenceFrames(seqId, initialFrames);
            var allCachedSpans = cache.QuerySpans(seqId, 0, 12, fps: 30.0);
            expect(allCachedSpans.Count == 1 && allCachedSpans[0] == new RenderCacheSpan(0, 12, 0.0, 12.0 / 30.0, RenderCacheState.Cached),
                "twelve contiguous cached frames coalesce into one Cached timeline span");

            // Edit clip spanning frames [4..8): new hashes invalidate only [4..8) and leave [0..4) and [8..12) Cached.
            var editedFrames = new (long Frame, long Hash)[4];
            for (var i = 0; i < 4; i++)
                editedFrames[i] = (4 + i, 0x9000L + i);
            var invalidatedCount = cache.UpdateSequenceFrames(seqId, editedFrames, pruneOrphanedTiles: true);
            var splitSpans = cache.QuerySpans(seqId, 0, 12, fps: 30.0);
            var summary = cache.GetSummary(seqId, 12);
            expect(invalidatedCount == 4 && splitSpans.Count == 3
                   && splitSpans[0].State == RenderCacheState.Cached && splitSpans[0].StartFrame == 0 && splitSpans[0].EndFrame == 4
                   && splitSpans[1].State == RenderCacheState.Uncached && splitSpans[1].StartFrame == 4 && splitSpans[1].EndFrame == 8
                   && splitSpans[2].State == RenderCacheState.Cached && splitSpans[2].StartFrame == 8 && splitSpans[2].EndFrame == 12
                   && summary.CachedFrames == 8 && summary.UncachedFrames == 4 && !cache.HasTile(0x1004L, 32, 32, RenderCacheTileFormat.Bgra8, out _),
                "editing frames [4..8) auto-invalidates only the edited span, prunes orphaned disk tiles, and keeps untouched spans Cached");

            // Deterministic disk-budget LRU eviction + live Configure (budget shrink + directory switch).
            var tileShape = RenderCacheTile.HeaderFor(1, 64, 64, RenderCacheTileFormat.Bgra8)!.Value;
            var oneTileBytes = (long)RenderCacheTile.HeaderBytes + tileShape.PayloadBytes;
            var lruCache = new SmartRenderCache(new RenderCacheSettings
            {
                CacheDirectory = dirB,
                DiskBudgetBytes = oneTileBytes * 3 + 128,
                UseGDeflate = false,
            });
            var tilePixels = MakeBgraFrame(64, 64, seed: 5);
            lruCache.TryWriteTile(101, 64, 64, RenderCacheTileFormat.Bgra8, tilePixels, out _);
            lruCache.TryWriteTile(102, 64, 64, RenderCacheTileFormat.Bgra8, tilePixels, out _);
            lruCache.TryWriteTile(103, 64, 64, RenderCacheTileFormat.Bgra8, tilePixels, out _);

            // Touch 101 so 102 becomes least-recently-used.
            var touched = lruCache.TryGetStreamableTile(101, 64, 64, RenderCacheTileFormat.Bgra8, out _, out _);
            lruCache.TryWriteTile(104, 64, 64, RenderCacheTileFormat.Bgra8, tilePixels, out _);
            var lruCorrect = touched
                             && lruCache.HasTile(101, 64, 64, RenderCacheTileFormat.Bgra8, out _)
                             && !lruCache.HasTile(102, 64, 64, RenderCacheTileFormat.Bgra8, out _)
                             && lruCache.HasTile(103, 64, 64, RenderCacheTileFormat.Bgra8, out _)
                             && lruCache.HasTile(104, 64, 64, RenderCacheTileFormat.Bgra8, out _)
                             && lruCache.EntryCount == 3 && lruCache.DiskUsageBytes <= lruCache.Settings.DiskBudgetBytes
                             && lruCache.Evictions == 1;
            expect(lruCorrect, "disk-budget LRU evicts the least-recently-used tile (102) while preserving recently-touched tile (101)");

            // Live budget shrink evicts down to 1 tile immediately; directory reconfigure re-hydrates from dirA.
            lruCache.Configure(lruCache.Settings with { DiskBudgetBytes = oneTileBytes + 64 });
            var shrunk = lruCache.EntryCount == 1 && lruCache.DiskUsageBytes <= lruCache.Settings.DiskBudgetBytes && lruCache.Evictions >= 3;
            lruCache.Configure(new RenderCacheSettings { CacheDirectory = dirA, DiskBudgetBytes = 64L << 20, UseGDeflate = false });
            var rehydrated = lruCache.EntryCount == 8 && lruCache.HasTile(0x1000L, 32, 32, RenderCacheTileFormat.Bgra8, out _);
            expect(shrunk && rehydrated,
                "live Configure enforces tightened disk budgets immediately and re-hydrates cleanly when cache directory changes");
        }
        finally
        {
            TryDeleteDir(dirA);
            TryDeleteDir(dirB);
        }
    }

    // ----- 3. render-cache-611-baker-idle-yield -----

    private static void BakerIdleYield(Action<bool, string> expect)
    {
        var dir = TempFolder("baker");
        try
        {
            var cache = new SmartRenderCache(new RenderCacheSettings
            {
                CacheDirectory = dir,
                DiskBudgetBytes = 32L << 20,
                UseGDeflate = true,
                IdleSettleMs = 0,
            });
            using var gate = new RenderCacheActivityGate(respectWorkScheduler: false);

            var pixels = MakeBgraFrame(64, 32, seed: 9);
            var orderBaked = new List<long>();
            using var startedBlockingFrame = new ManualResetEventSlim(false);
            using var releaseBlockingFrame = new ManualResetEventSlim(false);
            var blockTargetFrame = 2L;
            var blockTriggered = 0;
            var sawImmediateCancel = 0;

            using var baker = new SmartRenderCacheBaker(cache, gate, (job, ct) =>
            {
                if (job.SequenceId == 10 && job.FrameIndex == blockTargetFrame && Interlocked.Exchange(ref blockTriggered, 1) == 0)
                {
                    startedBlockingFrame.Set();
                    try
                    {
                        releaseBlockingFrame.Wait(5000, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        Interlocked.Exchange(ref sawImmediateCancel, 1);
                        throw;
                    }
                }

                ct.ThrowIfCancellationRequested();
                lock (orderBaked)
                    orderBaked.Add(job.FrameIndex);
                return new RenderCacheFrameData(pixels);
            });

            // 1) While Playback busy token is active, enqueued jobs stay Pending and 0 frames bake.
            var playback = gate.EnterBusy(RenderCacheBusyReason.Playback);
            var jobs = new RenderCacheBakeJob[6];
            for (var i = 0; i < jobs.Length; i++)
                jobs[i] = new RenderCacheBakeJob(10, i, 0x5000L + i, 64, 32, RenderCacheTileFormat.Bgra8);
            var queued = baker.EnqueueRange(10, jobs, priorityFrame: 2);
            Thread.Sleep(60);
            var spansWhilePlaying = cache.QuerySpans(10, 0, 6, 30.0);
            expect(queued == 6 && baker.JobsCompleted == 0 && gate.IsBusy
                   && spansWhilePlaying.Count == 1 && spansWhilePlaying[0].State == RenderCacheState.Pending,
                "active Playback busy token holds the low-priority baker idle with all queued frames Pending");

            // 2) Release Playback -> baker immediately begins at playhead priority frame (2); Scrub token interrupts mid-bake immediately.
            playback.Dispose();
            var enteredBlock = startedBlockingFrame.Wait(3000);
            var yieldClock = Stopwatch.StartNew();
            var scrub = gate.EnterBusy(RenderCacheBusyReason.Scrub);
            var yieldedFast = SpinWait.SpinUntil(() => Volatile.Read(ref sawImmediateCancel) == 1 && baker.JobsYielded >= 1, 2000);
            var yieldMs = yieldClock.ElapsedMilliseconds;
            var stateWhileScrubbing = cache.GetFrameState(10, 2);
            expect(enteredBlock && yieldedFast && yieldMs < 500 && gate.YieldCount >= 1 && stateWhileScrubbing == RenderCacheState.Pending,
                "Scrub busy token cancels in-flight bake immediately (< 500 ms) and returns the interrupted frame to Pending");

            // 3) Release Scrub -> baker resumes and drains all 6 frames cleanly (starting with priority frame 2).
            releaseBlockingFrame.Set();
            scrub.Dispose();
            var drained = baker.WaitUntilDrained(5000);
            var spansDone = cache.QuerySpans(10, 0, 6, 30.0);
            long firstBaked;
            lock (orderBaked)
                firstBaked = orderBaked.Count > 0 ? orderBaked[0] : -1;
            expect(drained && baker.JobsCompleted == 6 && firstBaked == 2
                   && spansDone.Count == 1 && spansDone[0].State == RenderCacheState.Cached,
                "releasing Scrub resumes baking playhead-first until every frame reaches Cached");

            // 4) Sequence edit invalidation drops queued stale jobs without baking them.
            using (gate.EnterBusy(RenderCacheBusyReason.Edit))
            {
                var seq2 = new RenderCacheBakeJob[4];
                for (var i = 0; i < 4; i++)
                    seq2[i] = new RenderCacheBakeJob(20, i, 0x7000L + i, 64, 32, RenderCacheTileFormat.Bgra8);
                baker.EnqueueRange(20, seq2, priorityFrame: 0);
                var dropped = baker.InvalidateSequence(20);
                expect(dropped == 4 && baker.JobsDroppedStale >= 4 && baker.GenerationOf(20) == 1
                       && cache.GetFrameState(20, 0) == RenderCacheState.Uncached,
                    "InvalidateSequence bumps generation, drops pending stale jobs, and resets frame state to Uncached");
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // ----- 4. dx12-turbo-611-texture-pool-pages -----

    private static void TexturePoolPages(Action<bool, string> expect)
    {
        using var gpu = GpuDevice.CreateD3D12(-1, 0, allowWarp: true, pipelineCacheFolder: "");
        var d3d12 = gpu.D3D12!;
        var pool = gpu.Textures;

        var t1 = pool.Rent(512, 512, Dxgi12Format.R16G16B16A16Float, GpuTextureUse.RenderTarget);
        var t2 = pool.Rent(1024, 512, Dxgi12Format.B8G8R8A8Unorm, GpuTextureUse.RenderTarget);
        var t3 = pool.Rent(256, 256, Dxgi12Format.R16G16B16A16Float, GpuTextureUse.RenderTarget | GpuTextureUse.UnorderedAccess);

        var allPlaced = t1.Dx12 is { IsPlaced: true } && t2.Dx12 is { IsPlaced: true } && t3.Dx12 is { IsPlaced: true };
        var distinctOffsets = t1.Dx12!.PlacementOffset != t2.Dx12!.PlacementOffset
                              && t2.Dx12.PlacementOffset != t3.Dx12!.PlacementOffset
                              && t1.Dx12.PlacementOffset != t3.Dx12.PlacementOffset;
        var viewsOk = t1.SrvIndex != uint.MaxValue && t1.RtvHandle.Ptr != 0
                      && t3.SrvIndex != uint.MaxValue && t3.UavIndex != uint.MaxValue && t3.RtvHandle.Ptr != 0;
        var page64 = GpuDevice.HeapPageBytes == 64UL << 20 && pool.PlacedPageCount == 1 && pool.PlacedPageBytes == 64UL << 20
                     && pool.PlacedTextureCount == 3 && pool.HeapPages is { CreateNotZeroedPages: >= 1 };
        expect(allPlaced && distinctOffsets && viewsOk && page64,
            "TexturePool places working textures into a single 64 MB CREATE_NOT_ZEROED heap page at distinct offsets with valid bindless views");

        // Steady-frame reuse allocates zero new placements and zero managed heap bytes.
        pool.Return(t1);
        var placementsBefore = pool.HeapPages!.TotalPlacements;
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var reused = pool.Rent(512, 512, Dxgi12Format.R16G16B16A16Float, GpuTextureUse.RenderTarget);
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        expect(ReferenceEquals(reused, t1) && pool.HeapPages.TotalPlacements == placementsBefore && allocAfter - allocBefore == 0,
            "returning and re-renting a pooled placed texture reuses it with 0 new placements and 0 managed allocations");

        // Deterministic empty-page release once retired textures pass the graphics fence.
        pool.EndFrame();
        d3d12.Graphics.Signal();
        var releasedBytes = pool.ReleaseFree();
        _ = d3d12.WaitIdle(2000);
        pool.EndFrame();
        expect(releasedBytes > 0 && pool.PlacedTextureCount == 0 && pool.PlacedPageCount == 0 && pool.PlacedPageBytes == 0 && pool.ReleasedPageCount >= 1,
            "emptying and retiring all pooled textures deterministically releases the empty 64 MB heap page back to Windows");

        // Oversized texture (> page size) falls back cleanly to a committed texture with zero leaks.
        using var tinyPages = new Dx12HeapPagePool(d3d12, pageBytes: 1UL << 20);
        using var big = Dx12Texture.CreatePlaced(d3d12, tinyPages, 1024, 1024, Dxgi12Format.R16G16B16A16Float, D3D12.ResourceFlagAllowRenderTarget, Dx12Usage.Common, "oversized fallback");
        expect(!big.IsPlaced && big.Resource != 0 && big.Srv != uint.MaxValue && big.Rtv.Ptr != 0
               && tinyPages.CommittedFallbacks == 1 && tinyPages.PageCount == 0,
            "a texture larger than one heap page falls back seamlessly to a committed texture without leaking a page");
    }

    // ----- 5. dx12-turbo-611-transient-aliasing -----

    private static void TransientAliasing(Action<bool, string> expect)
    {
        expect(Dx12TransientHeap.RecommendedBudgetBytes(4L << 30, unifiedMemory: false) == 32UL << 20
               && Dx12TransientHeap.RecommendedBudgetBytes(16L << 30, unifiedMemory: true) == 32UL << 20
               && Dx12TransientHeap.RecommendedBudgetBytes(8L << 30, unifiedMemory: false) == 64UL << 20
               && Dx12TransientHeap.RecommendedBudgetBytes(24L << 30, unifiedMemory: false) == 96UL << 20,
            "RecommendedBudgetBytes scales cleanly by VRAM tier (32 MB on 4 GB/UMA, 64 MB on 8 GB, 96 MB on 12+ GB)");

        using var gpu = WarpDevice(transientBytes: 32L << 20);
        var heap = gpu.Transient;
        using var list = Dx12CommandList.Create(gpu, gpu.Graphics, "golden transient aliasing");
        heap.BeginFrame();
        list.Begin();

        // Bucketed region matches GpuTextureRegion UV semantics.
        var region = heap.RentBucket(1000, 560);
        heap.Activate(list, region.Texture, Dx12Usage.RenderTarget);
        var uvMatch = region.Texture.Width == TexturePool.BucketSize(1000)
                      && region.Texture.Height == TexturePool.BucketSize(560)
                      && MathF.Abs(region.Uv.Z - 1000f / region.Texture.Width) < 1e-6f
                      && MathF.Abs(region.Uv.W - 560f / region.Texture.Height) < 1e-6f;
        heap.Return(region.Texture, Dx12Usage.ShaderResource);

        // Simulate 3 stacked 1080p-tier (1024x576 RGBA16F) layers each running 3 effect ping-pong steps + a 4-level Dual-Kawase blur.
        var kawase = new Dx12TransientKawasePyramid(heap);
        var maxPingPongSteps = 0;
        for (var layer = 0; layer < 3; layer++)
        {
            var pp = heap.CreatePingPong(1024, 576, Dxgi12Format.R16G16B16A16Float, bucketed: true);
            _ = pp.Begin(list, Dx12Usage.RenderTarget);
            for (var step = 0; step < 3; step++)
            {
                _ = pp.BeginStep(list, Dx12Usage.RenderTarget);
                _ = pp.CommitStep();
            }

            maxPingPongSteps = Math.Max(maxPingPongSteps, pp.StepsCompleted);
            var layerFinal = pp.TakeResult(list, Dx12Usage.ShaderResource);

            // Run Dual-Kawase glow pyramid while layerFinal is live, then return pyramid + layerFinal.
            kawase.Plan(1024, 576, reach: 16f, keep: 0);
            for (var lvl = 0; lvl < kawase.LevelCount; lvl++)
            {
                _ = kawase.AcquireDownLevel(list, lvl, Dx12Usage.RenderTarget);
                kawase.FinishDownLevel(list, lvl);
            }

            for (var lvl = kawase.LevelCount - 1; lvl > 0; lvl--)
            {
                _ = kawase.PrepareUpStep(list, lvl, Dx12Usage.RenderTarget);
                kawase.FinishUpStep(list, lvl);
            }

            var blurred = kawase.TakeResult(list, Dx12Usage.ShaderResource);
            heap.Return(blurred, Dx12Usage.ShaderResource);
            heap.Return(layerFinal, Dx12Usage.ShaderResource);
        }

        // Scoped zero-alloc lease releases its texture cleanly.
        var lease = heap.RentScoped(list, 512, 256, Dx12Usage.UnorderedAccess);
        lease.Use(list, Dx12Usage.ShaderResource);
        var liveWithLease = heap.LiveBytes;
        lease.Release();
        var liveAfterRelease = heap.LiveBytes;

        var stats = heap.FrameStats;
        var done = list.Submit();
        var gpuDone = gpu.Graphics.Fence.Wait(done, 5000);
        expect(uvMatch && maxPingPongSteps == 3 && liveWithLease > 0 && liveAfterRelease == 0 && !lease.IsActive && gpuDone,
            "RentBucket, Dx12TransientPingPong, Dx12TransientKawasePyramid, and Dx12TransientLease record valid aliasing barriers and finish cleanly on D3D12");
        var aliasingOk = stats.SavingsRatio >= 0.45 && stats.AliasedReuses > 0 && stats.SavedBytes > 0 && heap.Overflows == 0;
        expect(aliasingOk,
            "aliased 3-layer ping-pong + Dual-Kawase pyramid cuts transient VRAM by >= 45% with zero overflows"
            + (aliasingOk ? "" : string.Create(CultureInfo.InvariantCulture,
                $" (measured {stats.SavingsRatio * 100:0.0}% saved, peak {stats.FramePeakLiveBytes >> 20} MB vs {stats.FrameRequestedBytes >> 20} MB non-aliased, overflows {heap.Overflows})")));

        // TrimToBudget shrinks an oversized heap via fence-deferred GpuFrame.Retire (no WaitIdle).
        using var oversizedGpu = WarpDevice(transientBytes: 64L << 20);
        var oversized = oversizedGpu.Transient;
        oversized.BeginFrame();
        var held = oversized.Rent(128, 128);
        var refusedWhileLive = !oversized.TrimToBudget(32UL << 20);
        oversized.Return(held, Dx12Usage.ShaderResource);
        var trimmed = oversized.TrimToBudget(32UL << 20);
        expect(refusedWhileLive && trimmed && oversized.Capacity == 32UL << 20 && oversized.PlacedCount == 0,
            "TrimToBudget refuses while textures are live and shrinks an idle oversized heap to 32 MB behind the fence");
    }

    // ----- 6. dx12-turbo-611-loopback-and-strip-atlas -----

    private static void LoopbackAndStripAtlas(Action<bool, string> expect)
    {
        // Same-LUID DXGI surface sharing policy matrix.
        const long luidA = 0x1000_0001L, luidB = 0x1000_0002L;
        var allowSameLuid = ExportLoopbackPreview.CanShareSameLuidSurface(luidA, luidA, isWarp: false, softwareEncoder: false, takesP010: false, encoderD3D12Aware: true, envOverride: true);
        var denyCrossLuid = !ExportLoopbackPreview.CanShareSameLuidSurface(luidA, luidB, isWarp: false, softwareEncoder: false, takesP010: false, encoderD3D12Aware: true, envOverride: true);
        var denyWarp = !ExportLoopbackPreview.CanShareSameLuidSurface(luidA, luidA, isWarp: true, softwareEncoder: false, takesP010: false, encoderD3D12Aware: true, envOverride: true);
        var denySoft = !ExportLoopbackPreview.CanShareSameLuidSurface(luidA, luidA, isWarp: false, softwareEncoder: true, takesP010: false, encoderD3D12Aware: true, envOverride: true);
        var denyP010 = !ExportLoopbackPreview.CanShareSameLuidSurface(luidA, luidA, isWarp: false, softwareEncoder: false, takesP010: true, encoderD3D12Aware: true, envOverride: true);
        var denyNonAware = !ExportLoopbackPreview.CanShareSameLuidSurface(luidA, luidA, isWarp: false, softwareEncoder: false, takesP010: false, encoderD3D12Aware: false, envOverride: true);
        var denyEnvOff = !ExportLoopbackPreview.CanShareSameLuidSurface(luidA, luidA, isWarp: false, softwareEncoder: false, takesP010: false, encoderD3D12Aware: true, envOverride: false);
        var denyZeroLuid = !ExportLoopbackPreview.CanShareSameLuidSurface(0, 0, isWarp: false, softwareEncoder: false, takesP010: false, encoderD3D12Aware: true, envOverride: true);
        expect(allowSameLuid && denyCrossLuid && denyWarp && denySoft && denyP010 && denyNonAware && denyEnvOff && denyZeroLuid,
            "ExportLoopbackPreview.CanShareSameLuidSurface allows only same-LUID non-WARP 8-bit D3D12-aware hardware encoders and blocks cross-LUID/WARP/software/P010");

        // Real MFCreateDXGISurfaceBuffer + IMFDXGIBuffer::GetResource(IID_ID3D12Resource) round-trip on D3D12 WARP.
        MediaFoundation.Start();
        using var gpu = WarpDevice();
        using (var nv12 = Dx12Texture.Create(gpu, 128, 64, Dxgi12Format.Nv12, D3D12.ResourceFlagNone, Dx12Usage.Common, "golden loopback nv12"))
        {
            _ = Mf.TryCreateD3D12SyncObject(gpu.DevicePointer, out var sync);
            var sample = ExportLoopbackPreview.TryBuildSharedSurfaceSample(nv12, sync, sampleTime: 333_333, duration: 333_333);
            nint buf = 0, dxgiBuf = 0, gotRes = 0;
            try
            {
                var gotBuffer = sample != 0 && Mf.GetBufferByIndex(sample, 0, out buf) >= 0 && buf != 0;
                dxgiBuf = gotBuffer ? Com.Query(buf, MfIid.DxgiBuffer) : 0;
                var unwrapped = dxgiBuf != 0 && Mf.DxgiBufferGetResource(dxgiBuf, Iid.D3D12Resource, out gotRes) >= 0 && gotRes == nv12.Resource;
                var timeMatch = sample != 0 && Mf.SampleTime(sample) == 333_333 && Mf.SampleDuration(sample) == 333_333;
                expect(gotBuffer && unwrapped && timeMatch,
                    "TryBuildSharedSurfaceSample wraps a D3D12 NV12 ID3D12Resource into an IMFSample via MFCreateDXGISurfaceBuffer with zero D3D11");
            }
            finally
            {
                Com.Release(ref gotRes);
                Com.Release(ref dxgiBuf);
                Com.Release(ref buf);
                Com.Release(ref sample);
                Com.Release(ref sync);
            }
        }

        // StripAtlasLayout pure geometry tests (horizontal + wrapped multi-row + grid).
        var singleRow = StripAtlasLayout.ForFilmstrip(6, 16, 8);
        var wrapped = StripAtlasLayout.ForFilmstrip(6, 16, 8, maxAtlasWidth: 48);
        var grid = StripAtlasLayout.ForGrid(10, 4, 20, 12);
        expect(singleRow.Rows == 1 && singleRow.Columns == 6 && singleRow.AtlasWidth == 96 && singleRow.RectOf(5) == (80, 0, 16, 8)
               && wrapped.Columns == 3 && wrapped.Rows == 2 && wrapped.RectOf(4) == (16, 8, 16, 8)
               && grid.Columns == 4 && grid.Rows == 3 && grid.RectOf(9) == (20, 24, 20, 12),
            "StripAtlasLayout computes 1-row filmstrips, max-width wrapped atlases, and fixed-column sprite sheets accurately");

        // Real GPU strip-atlas single-readback helper test: 6 tiles (32x16 RGBA16F) 2x box-downsampled into ONE 16x8 wrapped atlas -> 1 readback!
        var tileColors = new (byte R, byte G, byte B)[]
        {
            (240, 20, 40), (30, 220, 50), (40, 60, 235),
            (230, 210, 25), (200, 40, 220), (35, 215, 225),
        };
        using var atlas = new Dx12StripAtlas(gpu, wrapped, useComputeDownsample: true);
        using var list = Dx12CommandList.Create(gpu, gpu.Graphics, "golden strip atlas");
        var sources = new Dx12Texture[tileColors.Length];
        try
        {
            list.Begin();
            for (var i = 0; i < tileColors.Length; i++)
            {
                var src = Dx12Texture.Create(gpu, 32, 16, Dxgi12Format.R16G16B16A16Float, D3D12.ResourceFlagAllowUnorderedAccess, Dx12Usage.UnorderedAccess, "golden atlas tile");
                sources[i] = src;
                var c = tileColors[i];
                Dx12Kernels.Clear(gpu, list, src.Uav, 32, 16, new System.Numerics.Vector4(c.R / 255f, c.G / 255f, c.B / 255f, 0.5f));
                src.Use(list, Dx12Usage.ShaderResource);
                atlas.StampTile(list, i, src.Srv, 32, 16, boxFactor: 2, outputBgra: true, opaqueAlpha: true);
            }

            var stripBgra = new byte[wrapped.StripBytes];
            atlas.ReadBackAsHorizontalStrip(list, stripBgra);

            var allMatch = atlas.TilesStamped == 6 && atlas.ReadbackCount == 1 && atlas.TotalBytesReadBack == wrapped.AtlasBytes;
            for (var i = 0; i < tileColors.Length && allMatch; i++)
            {
                var c = tileColors[i];
                for (var y = 0; y < wrapped.CellHeight && allMatch; y++)
                {
                    for (var x = 0; x < wrapped.CellWidth && allMatch; x++)
                    {
                        var at = y * wrapped.StripStride + (i * wrapped.CellWidth + x) * 4;
                        allMatch &= Math.Abs(stripBgra[at] - c.B) <= 2
                                    && Math.Abs(stripBgra[at + 1] - c.G) <= 2
                                    && Math.Abs(stripBgra[at + 2] - c.R) <= 2
                                    && stripBgra[at + 3] == 255;
                    }
                }
            }

            expect(allMatch,
                "Dx12StripAtlas stamps 6 supersampled tiles via CSStripAtlasBlit (GPU 2x2 box-downsample + BGRA pack) and unpacks all 6 tiles in 1 GPU->CPU readback");
        }
        finally
        {
            foreach (var src in sources)
                src?.Dispose();
        }

        // Exact CopyTextureRegion path (non-compute atlas) + ExtractTile check.
        var exactLayout = StripAtlasLayout.ForFilmstrip(2, 16, 8);
        using var exactAtlas = new Dx12StripAtlas(gpu, exactLayout, useComputeDownsample: false);
        using var exactSrc = Dx12Texture.Create(gpu, 16, 8, Dxgi12Format.B8G8R8A8Unorm, D3D12.ResourceFlagAllowRenderTarget, Dx12Usage.Common, "golden exact tile");
        list.Begin();
        exactSrc.Use(list, Dx12Usage.RenderTarget);
        list.FlushBarriers();
        var clearColor = stackalloc float[4];
        (clearColor[0], clearColor[1], clearColor[2], clearColor[3]) = (0.25f, 0.5f, 0.75f, 1.0f);
        list.List.ClearRenderTargetView(exactSrc.Rtv, clearColor);
        exactAtlas.StampTileExact(list, 0, exactSrc);
        exactAtlas.StampTileExact(list, 1, exactSrc);
        var exactOut = new byte[exactLayout.AtlasBytes];
        exactAtlas.ReadBackSingle(list, exactOut);
        var tile1 = new byte[16 * 8 * 4];
        StripAtlasLayout.ExtractTile(exactLayout, exactOut, 1, tile1);
        var exactOk = exactAtlas.TilesStamped == 2 && exactAtlas.ReadbackCount == 1
                      && Math.Abs(tile1[0] - 191) <= 2 && Math.Abs(tile1[1] - 128) <= 2 && Math.Abs(tile1[2] - 64) <= 2 && tile1[3] == 255;
        expect(exactOk, "Dx12StripAtlas exact CopyTextureRegion path packs tiles in 1 readback and ExtractTile recovers exact BGRA8 bytes");
    }

    // ----- v6.1.0 audit (GPU 2/2): pending-tile ownership on seek/cancel -----

    private static void PendingTileAbandon(Action<bool, string> expect)
    {
        var dir = TempFolder("abandon");
        try
        {
            var cache = new SmartRenderCache(new RenderCacheSettings { CacheDirectory = dir, DiskBudgetBytes = 64L << 20, UseGDeflate = false });
            const int w = 128, h = 64;
            const long hashA = 0x0A0B_0C0D_1111_2222L, hashB = 0x0A0B_0C0D_3333_4444L;
            var wrote = cache.TryWriteTile(hashA, w, h, RenderCacheTileFormat.Bgra8, MakeBgraFrame(w, h, 3), out _, sequenceId: 1, frameIndex: 0)
                        && cache.TryWriteTile(hashB, w, h, RenderCacheTileFormat.Bgra8, MakeBgraFrame(w, h, 5), out _, sequenceId: 1, frameIndex: 1);

            using var gpu = WarpDevice();
            using var streamer = new Dx12Streamer(gpu);
            streamer.StartAfterFirstFrame().GetAwaiter().GetResult();

            // Seek / cancel while in flight: the consumer gives the tile up; the streamer keeps it (texture alive) until its own fence passes.
            var pending = streamer.RequestRenderTile(cache, hashA, w, h, RenderCacheTileFormat.Bgra8, groupTag: 9);
            streamer.CancelRenderTiles(groupTag: 9);
            var owned = pending is not null && streamer.AbandonRenderTile(pending);
            var aliveWhileOwned = pending is { Texture: not null, Abandoned: true };
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (streamer.OutstandingRenderTiles > 0 && clock.ElapsedMilliseconds < 5000)
            {
                streamer.Poll();
                Thread.Sleep(1);
            }

            var releasedBehindTransferFence = pending is { Texture: null, State: StreamState.Stale or StreamState.Failed } && streamer.OutstandingRenderTiles == 0;
            expect(wrote && owned && aliveWhileOwned && releasedBehindTransferFence && streamer.TilesAbandoned == 1,
                "a cancelled in-flight tile is quarantined by Dx12Streamer (texture alive) and released only once its transfer fence passed");

            // A landed (Ready) tile is the consumer's: AbandonRenderTile declines it, the consumer fence-retires it.
            var ready = streamer.RequestRenderTile(cache, hashB, w, h, RenderCacheTileFormat.Bgra8, groupTag: 9);
            var landed = ready is not null && streamer.WaitForTile(ready, 5000);
            var declined = ready is not null && !streamer.AbandonRenderTile(ready);
            ready?.Dispose();
            expect(landed && declined && streamer.TilesAbandoned == 1,
                "a Ready tile is never taken back by the streamer: its owner retires it on the graphics fence");
        }
        finally
        {
            TryDeleteDir(dir);
        }

        var renderSrc = SourceProbe.Src("Compositor", "SceneRenderer.RenderCache.cs");
        var helper = renderSrc[renderSrc.IndexOf("private void AbandonPendingTile(", StringComparison.Ordinal)..];
        helper = helper[..helper.IndexOf("    }", StringComparison.Ordinal)];
        expect(!renderSrc.Contains("GpuFrame.Retire(_gpu, old)", StringComparison.Ordinal)
               && !renderSrc.Contains("GpuFrame.Retire(_gpu, pending)", StringComparison.Ordinal)
               && renderSrc.Contains("AbandonPendingTile(old);", StringComparison.Ordinal)
               && helper.Contains("streamer.AbandonRenderTile(tile)", StringComparison.Ordinal)
               && helper.Contains("tile.State == StreamState.Ready", StringComparison.Ordinal),
            "SceneRenderer never graphics-fence retires a pending tile: only a Ready one, everything else goes back to the streamer");
    }

    // ----- v6.1.0 audit (GPU 2/2): 21.5 s edit freeze / 1.7 s tab-switch hitch -----

    private static void BatchedStatusAndSync(Action<bool, string> expect)
    {
        var dir = TempFolder("batch");
        var dirB = TempFolder("hydrate");
        var dirIdle = TempFolder("idle");
        try
        {
            // 1. One StatusChanged per batch (EnqueueRange / InvalidateSequence), never one per frame.
            var cache = new SmartRenderCache(new RenderCacheSettings { CacheDirectory = dir, DiskBudgetBytes = 64L << 20, UseGDeflate = false });
            var raised = 0;
            cache.StatusChanged += _ => Interlocked.Increment(ref raised);
            using var gate = new RenderCacheActivityGate(respectWorkScheduler: false);
            using var busy = gate.EnterBusy(RenderCacheBusyReason.Playback);
            using (var baker = new SmartRenderCacheBaker(cache, gate, static (_, _) => null))
            {
                var jobs = new RenderCacheBakeJob[5000];
                for (var i = 0; i < jobs.Length; i++)
                    jobs[i] = new RenderCacheBakeJob(4, i, 0x7000_0000L + i, 64, 64, RenderCacheTileFormat.Bgra8);
                var added = baker.EnqueueRange(4, jobs, priorityFrame: 2500);
                var afterEnqueue = Volatile.Read(ref raised);
                var pendingMarked = cache.GetFrameState(4, 4999) == RenderCacheState.Pending;
                var dropped = baker.InvalidateSequence(4);
                var afterInvalidate = Volatile.Read(ref raised);
                expect(added == 5000 && afterEnqueue == 1 && pendingMarked && dropped == 5000 && afterInvalidate == 2
                       && cache.GetFrameState(4, 4999) == RenderCacheState.Uncached && baker.PendingCount == 0,
                    "EnqueueRange and InvalidateSequence of 5,000 frames each raise StatusChanged exactly once");
            }

            // 2. The disk index loads on a pool thread, and lands with one StatusChanged(0).
            var writer = new SmartRenderCache(new RenderCacheSettings { CacheDirectory = dirB, DiskBudgetBytes = 64L << 20, UseGDeflate = false });
            _ = writer.TryWriteTile(0x5151_0001L, 64, 64, RenderCacheTileFormat.Bgra8, MakeBgraFrame(64, 64, 9), out _, sequenceId: 1, frameIndex: 0);
            var reader = new SmartRenderCache(new RenderCacheSettings { CacheDirectory = dirB, DiskBudgetBytes = 64L << 20, UseGDeflate = false });
            var landedEvents = 0;
            reader.StatusChanged += seq => { if (seq == 0) Interlocked.Increment(ref landedEvents); };
            var coldBefore = !reader.IsHydrated;
            var started = reader.StartHydration();
            var hydrated = reader.WaitForHydration(5000) && started.IsCompleted && reader.IsHydrated;
            expect(coldBefore && hydrated && reader.HasActiveTiles && reader.HasTile(0x5151_0001L, 64, 64, RenderCacheTileFormat.Bgra8, out _)
                   && Volatile.Read(ref landedEvents) == 1,
                "SmartRenderCache loads its disk index on a pool thread (lookups never scan) and announces it once with StatusChanged(0)");

            var cacheSrc = SourceProbe.Src("Compositor", "Cache", "SmartRenderCache.cs");
            var lookup = cacheSrc[cacheSrc.IndexOf("    public bool TryGetStreamableTile(", StringComparison.Ordinal)..];
            lookup = lookup[..lookup.IndexOf("    /// <summary>", StringComparison.Ordinal)];
            expect(cacheSrc.Contains("private void EnsureHydratedLocked() => _ = StartHydrationLocked();", StringComparison.Ordinal)
                   && cacheSrc.Contains("Task.Run(() => Hydrate(directory, epoch))", StringComparison.Ordinal)
                   && lookup.Contains("VerifyIntervalTicks", StringComparison.Ordinal),
                "the render/UI-thread tile lookup never scans the directory and stats a tile file at most every 2 s");

            // 3. The document key: titles (style), captions, filters and color curves change the frame; untouched frames keep theirs.
            var doc = new TimelineDocument { NaturalWidth = 1920, NaturalHeight = 1080, FrameRate = FrameRate.Fps30 };
            var titles = new TimelineTrackModel { Kind = TimelineTrackKind.Video, TrackNumber = 1, Name = "Titles" };
            var captions = new TimelineTrackModel { Kind = TimelineTrackKind.Subtitle, TrackNumber = 2, Name = "Captions" };
            var title = new TimelineClip { ContentKind = LayerKind.Text, Start = 0, End = 2, State = new LayerState { Name = "T", TextContent = "Hello" } };
            var later = new TimelineClip { ContentKind = LayerKind.VideoFile, Start = 2, End = 4, SourcePath = @"C:\later.mp4", State = new LayerState { Name = "L" } };
            var caption = new TimelineClip { ContentKind = LayerKind.Text, Start = 0, End = 1, State = new LayerState { Name = "C", TextContent = "cap" } };
            titles.Clips.Add(title);
            titles.Clips.Add(later);
            captions.Clips.Add(caption);
            doc.Tracks.Add(titles);
            doc.Tracks.Add(captions);
            long H(double t) => RenderCacheController.ComputeDocumentFrameHash(doc, t, 1920, 1080, RenderCacheTileFormat.Bgra8, out _);
            var t0 = H(0.5);
            var t3 = H(3.0);
            title.State.FontColor = "#FF0000";
            var fontColor = H(0.5);
            title.State.FilterContrast = 1.3;
            var filter = H(0.5);
            title.State.Effects = [new EffectState { Type = "curves", On = false }];
            var curves = H(0.5);
            caption.State.TextContent = "caption edit";
            var captionEdit = H(0.5);
            expect(t0 != fontColor && fontColor != filter && filter != curves && curves != captionEdit && H(3.0) == t3,
                "the document scene key changes with title style, filters, color curves and caption text, and leaves untouched frames as they were");

            // 4. The controller: nothing to track -> no scan at all; tracking -> debounced off the UI thread, same key as the single-frame API.
            GoldenKit.EnsureApplication();
            var vm = new MainViewModel();
            vm.Document.NaturalWidth = 64;
            vm.Document.NaturalHeight = 64;
            vm.Document.FrameRate = FrameRate.Fps30;
            var track = new TimelineTrackModel { Kind = TimelineTrackKind.Video, TrackNumber = 1, Name = "V1" };
            for (var i = 0; i < 9; i++)
                track.Clips.Add(new TimelineClip { ContentKind = LayerKind.VideoFile, Start = i * 247.0, End = (i + 1) * 247.0, SourcePath = $@"C:\v{i}.mp4", State = new LayerState { Name = $"v{i}" } });
            vm.Document.Tracks.Add(track); // 37 minutes, 9 videos: the live-log repro shape
            var surface = new UnifiedTimelineControl();

            var idleCache = new SmartRenderCache(new RenderCacheSettings { CacheDirectory = dirIdle, DiskBudgetBytes = 64L << 20, UseGDeflate = false });
            using (var idle = new RenderCacheController(vm, surface, idleCache))
            {
                idleCache.WaitForHydration(5000);
                var worst = 0.0;
                for (var i = 0; i < 20; i++)
                {
                    var tick = System.Diagnostics.Stopwatch.GetTimestamp();
                    idle.OnTimelineChanged();
                    worst = Math.Max(worst, System.Diagnostics.Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
                }

                expect(idle.TrackingSkipped && idle.FullScans == 0 && !idle.SyncPending && idle.Baker.PendingCount == 0 && surface.RenderCacheSpans is null,
                    "with no bake provider and no tiles, an edit or tab switch skips the full-timeline hash loop and never spins the baker");
                expect(worst < 50,
                    "an edit / tab switch with nothing to track returns at once on the UI thread (no 36,000-frame scan)");
            }

            var liveCache = new SmartRenderCache(new RenderCacheSettings { CacheDirectory = dir, DiskBudgetBytes = 64L << 20, UseGDeflate = false });
            var probeHash = RenderCacheController.ComputeDocumentFrameHash(vm.Document, (10 + 0.5) / 30.0, 64, 64, liveCache.Settings.PreferredFormat, out _);
            _ = liveCache.TryWriteTile(probeHash, 64, 64, liveCache.Settings.PreferredFormat, new byte[64 * 64 * RenderCacheSettings.BytesPerSampleOf(liveCache.Settings.PreferredFormat) * (RenderCacheSettings.IsPlanar(liveCache.Settings.PreferredFormat) ? 3 : 2) / 2], out _);
            using (var live = new RenderCacheController(vm, surface, liveCache, new RenderCacheActivityGate(respectWorkScheduler: false), static (_, _) => null, sequenceId: 7))
            {
                var deferred = live.SyncPending && live.FullScans == 0;
                var tick = System.Diagnostics.Stopwatch.GetTimestamp();
                live.OnTimelineChanged();
                var requestMs = System.Diagnostics.Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                var flushed = live.FlushPendingSync(10_000);
                expect(deferred && flushed && live.FullScans == 1 && requestMs < 50,
                    "with tracking on, edits are debounced into ONE full-timeline scan on a pool thread (the UI thread only snapshots the clips)");
                expect(liveCache.GetFrameState(7, 10) == RenderCacheState.Cached && liveCache.GetFrameState(7, 11) == RenderCacheState.Uncached,
                    "the off-thread bulk scan produces the same frame keys as the single-frame API");
            }
        }
        finally
        {
            TryDeleteDir(dir);
            TryDeleteDir(dirB);
            TryDeleteDir(dirIdle);
        }

        var controllerSrc = SourceProbe.Src("Shell", "RenderCacheController.cs");
        var handler = controllerSrc[controllerSrc.IndexOf("    private void OnCacheStatusChanged(", StringComparison.Ordinal)..];
        handler = handler[..handler.IndexOf("    }", StringComparison.Ordinal)];
        var timelineSrc = SourceProbe.Src("Controls", "UnifiedTimelineControl.RenderCache.cs");
        expect(handler.Contains("QueueBarRefresh();", StringComparison.Ordinal) && !handler.Contains("CheckAccess", StringComparison.Ordinal)
               && !handler.Contains("RefreshTimelineBar", StringComparison.Ordinal)
               && controllerSrc.Contains("_dispatcher.BeginInvoke(DispatcherPriority.Background, () =>", StringComparison.Ordinal)
               && timelineSrc.Contains("clip.Freeze();", StringComparison.Ordinal),
            "OnCacheStatusChanged always coalesces onto the dispatcher at Background priority, and the cache-bar clip geometry is frozen (Law 2)");
    }
}
