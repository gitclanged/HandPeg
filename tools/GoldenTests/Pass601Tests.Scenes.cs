using System.IO.MemoryMappedFiles;
using HandPegApp;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Native;
using HandPegApp.Models.Effects;
using HandPegApp.Services;
using HandPegApp.Services.Gpu;

namespace HandPegGoldenTests;

// Pass 6.0.1 scenes through the live renderer (review F12, F18): SceneRenderer in this process, as PerfSweep60Tests and
// CachedFrameCommon60A4Tests make it, with the client's resource table written here as CompositorClient.SetResource writes it (a still with
// partial alpha, a LUT and a curve), each scene drawn by two renderers that differ only in what is compared, and read back in RGBA16F.
public static unsafe partial class Pass601Tests
{
    private const int SceneWidth = 96, SceneHeight = 48, StillId = 0, LutId = 1, CurveId = 2, LutSide = 9;

    private sealed class SceneRig : IDisposable
    {
        private readonly List<MemoryMappedFile> _sections = [];

        public SceneRig()
        {
            Gpu = GpuDevice.Create(-1);
            Shaders = new ShaderLibrary(Gpu);
            Shared = CompositorSharedMemory.Create("HandPeg.GoldenTests.601." + Guid.NewGuid().ToString("N"));
            Decoders = new DecoderPool(Gpu, Shared);
            Resources = new ResourceCache(Gpu, Shared);
            Output = Gpu.CreateTexture(SceneWidth, SceneHeight, DxgiFormat.R16G16B16A16Float, renderTarget: true);
            SetResource(StillId, GpuResourceKind.Still2D, SceneWidth, SceneHeight, 1, StillPixels());
            SetResource(LutId, GpuResourceKind.Lut3D, LutSide, LutSide, LutSide, LutTable());
            SetResource(CurveId, GpuResourceKind.Curve1D, 256, 1, 1, CurveTable());
        }

        public GpuDevice Gpu { get; }

        public ShaderLibrary Shaders { get; }

        public CompositorSharedMemory Shared { get; }

        public DecoderPool Decoders { get; }

        public ResourceCache Resources { get; }

        public GpuTexture Output { get; }

        public SceneRenderer Renderer() => new(Gpu, Shaders, Decoders, Resources);

        // One frame of `layer` drawn raw (premultiplied canvas, no background) with the scene's `flags`, finished and read back.
        public Float4Pixels Draw(SceneRenderer renderer, in GpuLayerDescriptor layer, int flags = 0)
        {
            var header = new FrameSceneHeader
            {
                CanvasWidth = SceneWidth, CanvasHeight = SceneHeight, OutputWidth = SceneWidth, OutputHeight = SceneHeight, ActiveLayerCount = 1, PlayheadSeconds = 1,
                Flags = flags,
            };
            Resources.BeginFrame();
            renderer.Render(header, new ReadOnlySpan<GpuLayerDescriptor>(in layer), Output, SceneWidth, SceneHeight, raw: true);
            GpuFrame.Finish(Gpu);
            var bytes = new byte[SceneWidth * SceneHeight * 8];
            GpuFrame.ReadBack(Gpu, Output, 0, bytes, SceneWidth * 8, SceneWidth * 8, SceneHeight);
            var halves = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(bytes);
            var pixels = new float[halves.Length];
            for (var i = 0; i < halves.Length; i++)
                pixels[i] = (float)halves[i];
            return new Float4Pixels(pixels);
        }

        // As CompositorClient.SetResource: the pixels in a section of their own, then the entry's seqlock write and the table's version.
        private void SetResource(int id, GpuResourceKind kind, int width, int height, int depth, byte[] pixels)
        {
            var section = MemoryMappedFile.CreateNew(CompositorProtocol.ResourceSection(Shared.BaseName, id, 1), pixels.Length);
            using (var view = section.CreateViewAccessor())
                view.WriteArray(0, pixels, 0, pixels.Length);
            _sections.Add(section);
            ref var entry = ref Shared.Resource(id);
            Interlocked.Exchange(ref entry.Generation, 0);
            (entry.Kind, entry.Width, entry.Height, entry.Depth, entry.Bytes, entry.ContentHash) = ((int)kind, width, height, depth, pixels.Length, 0);
            Volatile.Write(ref entry.Generation, 1);
            Interlocked.Increment(ref Shared.Control.ResourcesVersion);
        }

        public void Dispose()
        {
            GpuFrame.Finish(Gpu);
            Output.Dispose();
            Resources.Dispose();
            Decoders.Dispose();
            Shared.Dispose();
            Shaders.Dispose();
            Gpu.Dispose();
            foreach (var section in _sections)
                section.Dispose();
        }
    }

    private sealed class Float4Pixels(float[] rgba)
    {
        public float[] Rgba { get; } = rgba;

        // The largest channel difference from `other` (NaN anywhere: infinity) and where.
        public (double Worst, int At) Against(Float4Pixels other)
        {
            var (worst, at) = (0.0, 0);
            for (var i = 0; i < Rgba.Length; i++)
            {
                var d = Math.Abs((double)Rgba[i] - other.Rgba[i]);
                if (!(d <= worst))
                    (worst, at) = (double.IsNaN(d) ? double.PositiveInfinity : d, i / 4);
            }

            return (worst, at);
        }

        // Pixels whose alpha is strictly between 0 and 1 (the comparison covers partial alpha).
        public int Partial() => Enumerable.Range(0, Rgba.Length / 4).Count(i => Rgba[4 * i + 3] is > 0.02f and < 0.98f);
    }

    // The still: colour ramps across, alpha by bands (opaque, half, a quarter, then a ramp), straight BGRA8 as the client sends it.
    private static byte[] StillPixels()
    {
        var pixels = new byte[SceneWidth * SceneHeight * 4];
        for (var y = 0; y < SceneHeight; y++)
        {
            for (var x = 0; x < SceneWidth; x++)
            {
                var band = y * 4 / SceneHeight;
                var alpha = band switch { 0 => 255, 1 => 128, 2 => 64, _ => x * 255 / (SceneWidth - 1) };
                var i = 4 * (y * SceneWidth + x);
                (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = ((byte)(40 + x * 200 / SceneWidth), (byte)(30 + y * 180 / SceneHeight), (byte)((x * 7 + y * 13) % 256), (byte)alpha);
            }
        }

        return pixels;
    }

    // A LUT far from identity (RGBA32F, red fastest): a warm, lifted, cross-talking look.
    private static byte[] LutTable()
    {
        var table = new float[LutSide * LutSide * LutSide * 4];
        for (var b = 0; b < LutSide; b++)
        {
            for (var g = 0; g < LutSide; g++)
            {
                for (var r = 0; r < LutSide; r++)
                {
                    var (fr, fg, fb) = (r / (LutSide - 1f), g / (LutSide - 1f), b / (LutSide - 1f));
                    var i = 4 * ((b * LutSide + g) * LutSide + r);
                    (table[i], table[i + 1], table[i + 2], table[i + 3]) = (0.08f + 0.85f * MathF.Pow(fr, 0.8f), 0.05f + 0.7f * fg + 0.2f * fr * fb, 0.9f * fb * fb + 0.04f, 1);
                }
            }
        }

        return Bytes(table);
    }

    // A tone curve far from identity (256 x 1 RGBA32F: R, G, B per channel, A the master).
    private static byte[] CurveTable()
    {
        var table = new float[256 * 4];
        for (var k = 0; k < 256; k++)
        {
            var t = k / 255f;
            (table[4 * k], table[4 * k + 1], table[4 * k + 2], table[4 * k + 3]) = (MathF.Pow(t, 0.85f), t * t * (3 - 2 * t), 0.06f + 0.88f * t, MathF.Sqrt(t) * 0.5f + t * 0.5f);
        }

        return Bytes(table);
    }

    private static byte[] Bytes(float[] values) => System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    // A full-frame (or boxed) still layer with `effects`, its tables bound.
    private static GpuLayerDescriptor StillLayer(ReadOnlySpan<GpuEffectPacket> effects, float blurFill = 0, bool boxed = false)
    {
        var layer = default(GpuLayerDescriptor);
        layer.SourceKind = (int)GpuSourceKind.Still;
        (layer.StillResourceId, layer.LutResourceId, layer.CurveResourceId, layer.MaskResourceId) = (StillId, LutId, CurveId, -1);
        (layer.X, layer.Y, layer.Width, layer.Height) = boxed ? (SceneWidth / 4, SceneHeight / 4, SceneWidth / 2, SceneHeight / 2) : (0, 0, SceneWidth, SceneHeight);
        (layer.AnchorX, layer.AnchorY, layer.Opacity, layer.BlurFillRadius) = (0.5f, 0.5f, 1, blurFill);
        (layer.CropRight, layer.CropBottom) = (1, 1);
        layer.Flags = GpuLayerDescriptor.FlagVisible;
        layer.EffectCount = effects.Length;
        for (var k = 0; k < effects.Length; k++)
            layer.Effects[k] = effects[k];
        return layer;
    }

    // Color Studio's two packets away from neutral, the layer's curve and LUT both its own (GpuColorTables.StudioTablesLane), LUT mix 0.7.
    private static (GpuEffectPacket P, GpuEffectPacket Q) StudioPackets() =>
        (new GpuEffectPacket(GpuShaderSlot.ColorStudio, 0.12f, -0.06f, 0.08f, 0.03f, 0.1f, -0.08f, 0.05f, 1.15f),
         new GpuEffectPacket(GpuShaderSlot.ColorStudio, 0.04f, -0.03f, 0.05f, 0.02f, 0.06f, 0.9f, 0.03f, GpuColorTables.StudioTablesLane(0.7, curves: true, lut: true)));
}
