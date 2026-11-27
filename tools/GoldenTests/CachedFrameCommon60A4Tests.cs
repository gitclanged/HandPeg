using System.IO;
using HandPegApp;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0A4 A1 on a real renderer in this process: a cached NV12 frame (FrameCache, as a decode lane caches it) drawn by SceneRenderer
/// rests in COMMON afterwards. The renderer used to move it to SHADER_RESOURCE on its first draw and never back, so a recycled frame's
/// decode-lane copy (its private copy queue, no barrier) wrote a resource in the wrong layout. Every line says what it proved.
/// </summary>
public static class CachedFrameCommon60A4Tests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("d3d12-60a4-cached-frame-common", "# A cached NV12 frame drawn by SceneRenderer stays in COMMON (FrameCache's contract): no barrier leaves it in SHADER_RESOURCE.", CachedFrameCommon);
    }

    private static void CachedFrameCommon(Action<bool, string> expect)
    {
        const int W = 256, H = 144;
        var folder = Path.Combine(Path.GetTempPath(), "HandPeg.GoldenTests.A1." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "a1.bin");
            File.WriteAllBytes(path, new byte[16]);
            using var gpu = GpuDevice.Create(-1);
            using var shaders = new ShaderLibrary(gpu);
            using var shared = CompositorSharedMemory.Create("HandPeg.GoldenTests.A1." + Guid.NewGuid().ToString("N"));
            using var decoders = new DecoderPool(gpu, shared);
            using var resources = new ResourceCache(gpu, shared);
            using var renderer = new SceneRenderer(gpu, shaders, decoders, resources);
            using var output = gpu.CreateTexture(W, H, DxgiFormat.R16G16B16A16Float, renderTarget: true);

            // Source 1 as CompositorClient.SetSource writes it, then the worker's turn; its frame at 1 s cached as a decode lane caches one.
            ref var entry = ref shared.Source(1);
            (entry.Kind, entry.StreamIndex, entry.IFrameCount, entry.PathHash) = ((int)GpuSourceKind.Media, 0, 0, CompositorSharedMemory.PathHash(path));
            CompositorSharedMemory.WriteString(entry.Path, path);
            Volatile.Write(ref entry.Generation, 1);
            Interlocked.Increment(ref shared.Control.SourcesVersion);
            decoders.SyncSources();
            decoders.StampsBackForTests(10_000);
            var frame = decoders.Cache.Rent(64, 64, tenBit: false, software: true);
            (frame.Source, frame.Time, frame.Until, frame.Closed) = (decoders.SerialOf(1), 1.0, 1.0 + 1 / 30.0, true);
            decoders.Cache.Insert(frame);
            expect(frame.Planar is { Usage: Dx12Usage.Common }, "a cache frame rests in COMMON before any draw");

            var layers = new GpuLayerDescriptor[1];
            ref var layer = ref layers[0];
            layer.SourceKind = (int)GpuSourceKind.Media;
            (layer.SourceId, layer.MediaSeconds, layer.ClipKey) = (1, 1.001, 7);
            (layer.X, layer.Y, layer.Width, layer.Height) = (0, 0, W, H);
            (layer.AnchorX, layer.AnchorY, layer.Opacity) = (0.5f, 0.5f, 1);
            (layer.MaskResourceId, layer.LutResourceId, layer.CurveResourceId, layer.StillResourceId) = (-1, -1, -1, -1);
            (layer.CropRight, layer.CropBottom) = (1, 1);
            layer.Flags = GpuLayerDescriptor.FlagVisible;
            var header = new FrameSceneHeader { CanvasWidth = W, CanvasHeight = H, OutputWidth = W, OutputHeight = H, ActiveLayerCount = 1, PlayheadSeconds = 1.001 };

            // Drawn twice (a first draw and a redraw of a frame already drawn), each submitted and finished.
            var drawn = true;
            for (var i = 0; i < 2; i++)
            {
                renderer.Render(header, layers, output, W, H, raw: true);
                GpuFrame.Finish(gpu);
                drawn &= decoders.LastFrameExact;
            }

            expect(drawn, "the renderer drew the cached frame both times (exact)");
            expect(frame.Planar is { Usage: Dx12Usage.Common }, "after both draws the frame is still in COMMON, where a decode lane's copy queue writes it when it is recycled");
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
                // Still open by a decode lane's failed probe of the stand-in file: left in the temp folder.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
