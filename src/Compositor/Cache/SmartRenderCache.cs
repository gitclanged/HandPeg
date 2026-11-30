using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.Native;
using HandPegApp.Models.Effects;
using HandPegApp.Services;
using HandPegApp.Services.Gpu;

namespace HandPegApp.Compositor.Cache;

/// <summary>Timeline-bar render cache state for a frame or contiguous frame span.</summary>
public enum RenderCacheState : byte
{
    /// <summary>No cached tile on disk and not queued for background baking.</summary>
    Uncached = 0,

    /// <summary>Queued for idle-gated background baking (or yielded mid-bake).</summary>
    Pending = 1,

    /// <summary>Currently being rendered / GDeflate-compressed by the background baker.</summary>
    Baking = 2,

    /// <summary>Valid content-hashed tile on disk ready for zero-CPU DirectStorage streaming or export reuse.</summary>
    Cached = 3,
}

/// <summary>Contiguous half-open span <c>[StartFrame, EndFrame)</c> sharing one <see cref="RenderCacheState"/> for the timeline bar.</summary>
public readonly record struct RenderCacheSpan(
    long StartFrame,
    long EndFrame,
    double StartSeconds,
    double EndSeconds,
    RenderCacheState State)
{
    public long FrameCount => Math.Max(0, EndFrame - StartFrame);
}

/// <summary>Summary snapshot of a sequence's smart render cache coverage and disk budget.</summary>
public readonly record struct RenderCacheSummary(
    int CachedFrames,
    int PendingFrames,
    int BakingFrames,
    int UncachedFrames,
    long DiskUsageBytes,
    long DiskBudgetBytes,
    int TileCount,
    long Evictions,
    long Invalidations);

/// <summary>Telemetry for direct <see cref="GpuExport"/> tile reuse hits and misses.</summary>
public readonly record struct RenderCacheExportStats(long Hits, long Misses, long BytesReused);

/// <summary>
/// Fixed 512-byte little-endian header of an on-disk Smart Render Cache tile (<c>.hprc</c>).
/// Payload immediately follows at byte offset <see cref="RenderCacheTile.HeaderBytes"/> (512), aligned for NVMe
/// sector reads and DirectStorage <see cref="DStorageRequest"/> straight into VRAM.
/// </summary>
public readonly record struct RenderCacheTileHeader(
    long ContentHash,
    long SequenceId,
    long FrameIndex,
    int Width,
    int Height,
    RenderCacheTileFormat TileFormat,
    uint DxgiFormat,
    uint RowPitch,
    uint ChromaRowPitch,
    uint ChromaOffset,
    uint PayloadBytes,
    uint StoredBytes,
    byte Compression,
    uint PayloadCrc32,
    uint StoredCrc32 = 0)
{
    public bool IsPlanar => RenderCacheSettings.IsPlanar(TileFormat);

    public bool IsCompressed => Compression == DStorage.CompressionGDeflate;

    public int BytesPerSample => RenderCacheSettings.BytesPerSampleOf(TileFormat);

    /// <summary>Tight (unpadded) row bytes of the primary/luma plane.</summary>
    public int RowBytes => Width * BytesPerSample;

    /// <summary>Tight (unpadded) row bytes of the interleaved chroma plane (0 for single-plane formats).</summary>
    public int ChromaRowBytes => IsPlanar ? ((Width + 1) / 2) * 2 * BytesPerSample : 0;

    /// <summary>Number of chroma rows (0 for single-plane formats).</summary>
    public int ChromaRows => IsPlanar ? (Height + 1) / 2 : 0;

    /// <summary>Total tight byte length expected by <see cref="RenderCacheTile.ToFootprint"/> / <see cref="RenderCacheTile.FromFootprint"/>.</summary>
    public long TightBytes => IsPlanar
        ? (long)RowBytes * Height + (long)ChromaRowBytes * ChromaRows
        : (long)RowBytes * Height;
}

/// <summary>
/// Binary layout, D3D12 copyable-footprint packing, CRC32 verification, and header serialization for Smart Render Cache
/// frame tiles (<c>.hprc</c>). Pure managed code with no D3D12 device dependency (usable from editor, worker, and tests).
/// </summary>
public static class RenderCacheTile
{
    public const int HeaderBytes = 512;
    public const string Extension = ".hprc";
    private const ulong Magic = 0x3130_3043_5247_5048; // "HPGRC001"
    private const int Version = 1;

    /// <summary>D3D12_TEXTURE_DATA_PITCH_ALIGNMENT (256 bytes) and D3D12_TEXTURE_DATA_PLACEMENT_ALIGNMENT (512 bytes).</summary>
    public const uint PitchAlignment = D3D12.TexturePitchAlignment;
    public const uint PlacementAlignment = D3D12.TexturePlacementAlignment;

    private static readonly uint[] CrcTable = BuildCrcTable();

    public static uint AlignUp(uint value, uint alignment) => (value + alignment - 1) & ~(alignment - 1);

    /// <summary>Computes the exact D3D12 copyable-footprint header (uncompressed) for a tile shape; null if invalid.</summary>
    public static RenderCacheTileHeader? HeaderFor(
        long contentHash,
        int width,
        int height,
        RenderCacheTileFormat format,
        long sequenceId = 0,
        long frameIndex = -1)
    {
        if (contentHash == 0 || width <= 0 || height <= 0 || width > D3D12.MaxTexture2D || height > D3D12.MaxTexture2D)
            return null;

        var dxgi = RenderCacheSettings.DxgiFormatOf(format);
        var bps = RenderCacheSettings.BytesPerSampleOf(format);
        var rowBytes = (long)width * bps;
        if (rowBytes <= 0 || rowBytes > int.MaxValue - PitchAlignment)
            return null;

        var rowPitch = AlignUp((uint)rowBytes, PitchAlignment);
        if (!RenderCacheSettings.IsPlanar(format))
        {
            var payload = (long)rowPitch * (height - 1) + rowBytes;
            if (payload is <= 0 or > int.MaxValue)
                return null;
            return new RenderCacheTileHeader(contentHash, sequenceId, frameIndex, width, height, format, dxgi,
                rowPitch, 0, 0, (uint)payload, (uint)payload, DStorage.CompressionNone, 0);
        }

        // Planar NV12 / P010: plane 0 (Y) padded to 256B rows, plane 1 (UV) starts at 512B-aligned offset.
        var lumaBlock = (long)rowPitch * height;
        var chromaOffset = ((lumaBlock + PlacementAlignment - 1) / PlacementAlignment) * PlacementAlignment;
        var chromaRowBytes = (long)((width + 1) / 2) * 2 * bps;
        var chromaRows = (height + 1) / 2;
        var chromaPitch = AlignUp((uint)chromaRowBytes, PitchAlignment);
        var total = chromaOffset + (long)chromaPitch * Math.Max(chromaRows - 1, 0) + chromaRowBytes;
        if (chromaOffset > uint.MaxValue || total is <= 0 or > int.MaxValue)
            return null;

        return new RenderCacheTileHeader(contentHash, sequenceId, frameIndex, width, height, format, dxgi,
            rowPitch, chromaPitch, (uint)chromaOffset, (uint)total, (uint)total, DStorage.CompressionNone, 0);
    }

    /// <summary>Packs tight pixel rows (single-plane BGRA8/RGBA16F or planar NV12/P010) into D3D12 copyable-footprint bytes.</summary>
    public static byte[] ToFootprint(in RenderCacheTileHeader header, ReadOnlySpan<byte> tight)
    {
        if (tight.Length < header.TightBytes)
            throw new ArgumentException($"Tight pixel span ({tight.Length} B) is smaller than required ({header.TightBytes} B).", nameof(tight));

        var payload = new byte[header.PayloadBytes];
        ToFootprint(header, tight, payload);
        return payload;
    }

    /// <summary>Packs tight pixel rows into <paramref name="destination"/> (at least <see cref="RenderCacheTileHeader.PayloadBytes"/>).</summary>
    public static void ToFootprint(in RenderCacheTileHeader header, ReadOnlySpan<byte> tight, Span<byte> destination)
    {
        if (tight.Length < header.TightBytes)
            throw new ArgumentException($"Tight pixel span ({tight.Length} B) is smaller than required ({header.TightBytes} B).", nameof(tight));
        if (destination.Length < header.PayloadBytes)
            throw new ArgumentException($"Footprint buffer ({destination.Length} B) is smaller than required ({header.PayloadBytes} B).", nameof(destination));

        destination[..(int)header.PayloadBytes].Clear();
        var rowBytes = header.RowBytes;
        var pitch = (int)header.RowPitch;
        for (var y = 0; y < header.Height; y++)
            tight.Slice(y * rowBytes, rowBytes).CopyTo(destination.Slice(y * pitch, rowBytes));

        if (!header.IsPlanar)
            return;

        var srcChroma = tight.Slice(rowBytes * header.Height);
        var dstChroma = destination.Slice((int)header.ChromaOffset);
        var chromaRowBytes = header.ChromaRowBytes;
        var chromaPitch = (int)header.ChromaRowPitch;
        for (var y = 0; y < header.ChromaRows; y++)
            srcChroma.Slice(y * chromaRowBytes, chromaRowBytes).CopyTo(dstChroma.Slice(y * chromaPitch, chromaRowBytes));
    }

    /// <summary>Unpacks D3D12 copyable-footprint bytes back into tight rows (single-plane or planar NV12/P010).</summary>
    public static void FromFootprint(in RenderCacheTileHeader header, ReadOnlySpan<byte> payload, Span<byte> tight)
    {
        if (payload.Length < header.PayloadBytes)
            throw new ArgumentException($"Footprint payload ({payload.Length} B) is smaller than required ({header.PayloadBytes} B).", nameof(payload));
        if (tight.Length < header.TightBytes)
            throw new ArgumentException($"Tight destination ({tight.Length} B) is smaller than required ({header.TightBytes} B).", nameof(tight));

        var rowBytes = header.RowBytes;
        var pitch = (int)header.RowPitch;
        for (var y = 0; y < header.Height; y++)
            payload.Slice(y * pitch, rowBytes).CopyTo(tight.Slice(y * rowBytes, rowBytes));

        if (!header.IsPlanar)
            return;

        var srcChroma = payload.Slice((int)header.ChromaOffset);
        var dstChroma = tight.Slice(rowBytes * header.Height);
        var chromaRowBytes = header.ChromaRowBytes;
        var chromaPitch = (int)header.ChromaRowPitch;
        for (var y = 0; y < header.ChromaRows; y++)
            srcChroma.Slice(y * chromaPitch, chromaRowBytes).CopyTo(dstChroma.Slice(y * chromaRowBytes, chromaRowBytes));
    }

    public static byte[] FromFootprint(in RenderCacheTileHeader header, ReadOnlySpan<byte> payload)
    {
        var tight = new byte[header.TightBytes];
        FromFootprint(header, payload, tight);
        return tight;
    }

    public static void WriteHeader(Span<byte> into, in RenderCacheTileHeader header)
    {
        into[..HeaderBytes].Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(into, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(into[8..], Version);
        BinaryPrimitives.WriteInt64LittleEndian(into[16..], header.ContentHash);
        BinaryPrimitives.WriteInt64LittleEndian(into[24..], header.SequenceId);
        BinaryPrimitives.WriteInt64LittleEndian(into[32..], header.FrameIndex);
        BinaryPrimitives.WriteInt32LittleEndian(into[40..], header.Width);
        BinaryPrimitives.WriteInt32LittleEndian(into[44..], header.Height);
        into[48] = (byte)header.TileFormat;
        into[49] = header.Compression;
        BinaryPrimitives.WriteUInt32LittleEndian(into[52..], header.DxgiFormat);
        BinaryPrimitives.WriteUInt32LittleEndian(into[56..], header.RowPitch);
        BinaryPrimitives.WriteUInt32LittleEndian(into[60..], header.ChromaRowPitch);
        BinaryPrimitives.WriteUInt32LittleEndian(into[64..], header.ChromaOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(into[68..], header.PayloadBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(into[72..], header.StoredBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(into[76..], header.PayloadCrc32);
        BinaryPrimitives.WriteUInt32LittleEndian(into[80..], header.StoredCrc32);
    }

    public static RenderCacheTileHeader? ReadHeader(ReadOnlySpan<byte> from)
    {
        if (from.Length < HeaderBytes || BinaryPrimitives.ReadUInt64LittleEndian(from) != Magic || BinaryPrimitives.ReadInt32LittleEndian(from[8..]) != Version)
            return null;

        var formatByte = from[48];
        if (formatByte > (byte)RenderCacheTileFormat.P010)
            return null;

        var header = new RenderCacheTileHeader(
            ContentHash: BinaryPrimitives.ReadInt64LittleEndian(from[16..]),
            SequenceId: BinaryPrimitives.ReadInt64LittleEndian(from[24..]),
            FrameIndex: BinaryPrimitives.ReadInt64LittleEndian(from[32..]),
            Width: BinaryPrimitives.ReadInt32LittleEndian(from[40..]),
            Height: BinaryPrimitives.ReadInt32LittleEndian(from[44..]),
            TileFormat: (RenderCacheTileFormat)formatByte,
            DxgiFormat: BinaryPrimitives.ReadUInt32LittleEndian(from[52..]),
            RowPitch: BinaryPrimitives.ReadUInt32LittleEndian(from[56..]),
            ChromaRowPitch: BinaryPrimitives.ReadUInt32LittleEndian(from[60..]),
            ChromaOffset: BinaryPrimitives.ReadUInt32LittleEndian(from[64..]),
            PayloadBytes: BinaryPrimitives.ReadUInt32LittleEndian(from[68..]),
            StoredBytes: BinaryPrimitives.ReadUInt32LittleEndian(from[72..]),
            Compression: from[49],
            PayloadCrc32: BinaryPrimitives.ReadUInt32LittleEndian(from[76..]),
            StoredCrc32: BinaryPrimitives.ReadUInt32LittleEndian(from[80..]));

        var expected = HeaderFor(header.ContentHash, header.Width, header.Height, header.TileFormat, header.SequenceId, header.FrameIndex);
        if (expected is not { } shape || shape.DxgiFormat != header.DxgiFormat || shape.RowPitch != header.RowPitch
            || shape.ChromaRowPitch != header.ChromaRowPitch || shape.ChromaOffset != header.ChromaOffset
            || shape.PayloadBytes != header.PayloadBytes || header.StoredBytes == 0
            || header.Compression > DStorage.CompressionGDeflate
            || (header.Compression == DStorage.CompressionNone && header.StoredBytes != header.PayloadBytes))
            return null;

        return header;
    }

    public static bool Matches(in RenderCacheTileHeader header, long contentHash, int width, int height, RenderCacheTileFormat format) =>
        header.ContentHash == contentHash && header.Width == width && header.Height == height && header.TileFormat == format;

    /// <summary>Standard IEEE 802.3 CRC-32 over <paramref name="data"/> (zero allocations).</summary>
    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF_FFFFu;
        var table = CrcTable;
        foreach (var b in data)
            crc = table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (var i = 0u; i < 256; i++)
        {
            var c = i;
            for (var bit = 0; bit < 8; bit++)
                c = (c & 1) != 0 ? 0xEDB8_8320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }

        return table;
    }
}

/// <summary>
/// Deterministic content-hash generator for Smart Render Cache tiles. Any edit to clip timing, transform, crop,
/// opacity, blend, effects, masks, LUTs, curves, stills, extensions, audio bands, or output size/format yields a
/// distinct 64-bit hash — auto-invalidating affected spans while preserving unedited spans and enabling direct reuse
/// between preview playback and <see cref="GpuExport"/>.
/// </summary>
public static class SmartRenderCacheKey
{
    private const int RenderHeaderFlagsMask = FrameSceneHeader.FlagRawOutput | FrameSceneHeader.FlagDepthRails;
    private const int RenderLayerFlagsExclude = GpuLayerDescriptor.FlagSelected | GpuLayerDescriptor.FlagSelectedTrack;

    /// <summary>
    /// Computes the deterministic content hash of a rendered frame from its scene header, active layers, optional
    /// layer extensions, and resolved resource/source content hashes. Allocation-free.
    /// </summary>
    public static long ComputeFrameHash(
        in FrameSceneHeader header,
        ReadOnlySpan<GpuLayerDescriptor> layers,
        ReadOnlySpan<GpuLayerExtension> extensions,
        int outputWidth,
        int outputHeight,
        RenderCacheTileFormat format,
        Func<int, long>? resourceContentHash = null,
        Func<int, long>? sourcePathHash = null)
    {
        var hash = default(GpuHash)
            .Add("render-tile-v1")
            .Add(header.CanvasWidth)
            .Add(header.CanvasHeight)
            .Add(outputWidth)
            .Add(outputHeight)
            .Add((int)format)
            .Add(header.ViewMode)
            .Add(header.Flags & RenderHeaderFlagsMask)
            .Add(BitConverter.SingleToInt32Bits(header.BackgroundR))
            .Add(BitConverter.SingleToInt32Bits(header.BackgroundG))
            .Add(BitConverter.SingleToInt32Bits(header.BackgroundB))
            .Add(BitConverter.SingleToInt32Bits(header.AudioBass))
            .Add(BitConverter.SingleToInt32Bits(header.AudioMid))
            .Add(BitConverter.SingleToInt32Bits(header.AudioHigh))
            .Add(header.RaytracingRequest);

        if (header.ViewMode != 0)
        {
            hash = hash
                .Add(BitConverter.SingleToInt32Bits(header.CameraYaw))
                .Add(BitConverter.SingleToInt32Bits(header.CameraPitch))
                .Add(BitConverter.SingleToInt32Bits(header.CameraZoom))
                .Add(BitConverter.SingleToInt32Bits(header.ExplodedZSpread))
                .Add(header.ExplodedDepth);
        }

        var active = Math.Min(Math.Max(header.ActiveLayerCount, 0), layers.Length);
        hash = hash.Add(active);
        for (var i = 0; i < active; i++)
        {
            ref readonly var layer = ref layers[i];
            if ((layer.Flags & GpuLayerDescriptor.FlagVisible) == 0)
                continue;

            var srcPath = layer.SourcePathHash != 0 ? layer.SourcePathHash : sourcePathHash?.Invoke(layer.SourceId) ?? 0;
            var quantizedMedia = double.IsFinite(layer.MediaSeconds) ? (long)Math.Round(layer.MediaSeconds * 100_000.0) : long.MinValue;
            var quantizedPrev = double.IsFinite(layer.PreviousMoment) ? (long)Math.Round(layer.PreviousMoment * 100_000.0) : long.MinValue;

            hash = hash
                .Add(layer.ClipKey)
                .Add(layer.SourceKind)
                .Add(srcPath)
                .Add(quantizedMedia)
                .Add(layer.PatternKind)
                .Add(layer.Flags & ~RenderLayerFlagsExclude)
                .Add(layer.BlendMode)
                .Add(BitConverter.SingleToInt32Bits(layer.CropLeft))
                .Add(BitConverter.SingleToInt32Bits(layer.CropTop))
                .Add(BitConverter.SingleToInt32Bits(layer.CropRight))
                .Add(BitConverter.SingleToInt32Bits(layer.CropBottom))
                .Add(BitConverter.SingleToInt32Bits(layer.X))
                .Add(BitConverter.SingleToInt32Bits(layer.Y))
                .Add(BitConverter.SingleToInt32Bits(layer.Width))
                .Add(BitConverter.SingleToInt32Bits(layer.Height))
                .Add(BitConverter.SingleToInt32Bits(layer.Rotation))
                .Add(BitConverter.SingleToInt32Bits(layer.AnchorX))
                .Add(BitConverter.SingleToInt32Bits(layer.AnchorY))
                .Add(BitConverter.SingleToInt32Bits(layer.Opacity))
                .Add(BitConverter.SingleToInt32Bits(layer.BlurFillRadius))
                .Add(layer.BlurFillPasses)
                .Add(BitConverter.SingleToInt32Bits(layer.BlurFillDim))
                .Add(BitConverter.SingleToInt32Bits(layer.SolidR))
                .Add(BitConverter.SingleToInt32Bits(layer.SolidG))
                .Add(BitConverter.SingleToInt32Bits(layer.SolidB))
                .Add(BitConverter.SingleToInt32Bits(layer.SolidA))
                .Add(BitConverter.SingleToInt32Bits(layer.ZDepth))
                .Add(BitConverter.SingleToInt32Bits(layer.TiltX))
                .Add(BitConverter.SingleToInt32Bits(layer.TiltY))
                .Add(layer.AiInputs)
                .Add(layer.AiFrameTag)
                .Add(ResolveResource(layer.MaskResourceId, resourceContentHash))
                .Add(ResolveResource(layer.LutResourceId, resourceContentHash))
                .Add(ResolveResource(layer.CurveResourceId, resourceContentHash))
                .Add(ResolveResource(layer.StillResourceId, resourceContentHash));

            if ((layer.Flags & GpuLayerDescriptor.FlagShutterPlace) != 0)
            {
                hash = hash
                    .Add(BitConverter.SingleToInt32Bits(layer.ShutterFromX))
                    .Add(BitConverter.SingleToInt32Bits(layer.ShutterFromY))
                    .Add(BitConverter.SingleToInt32Bits(layer.ShutterFromWidth))
                    .Add(BitConverter.SingleToInt32Bits(layer.ShutterFromHeight))
                    .Add(BitConverter.SingleToInt32Bits(layer.ShutterFromRotation))
                    .Add(BitConverter.SingleToInt32Bits(layer.ShutterToX))
                    .Add(BitConverter.SingleToInt32Bits(layer.ShutterToY))
                    .Add(BitConverter.SingleToInt32Bits(layer.ShutterToWidth))
                    .Add(BitConverter.SingleToInt32Bits(layer.ShutterToHeight))
                    .Add(BitConverter.SingleToInt32Bits(layer.ShutterToRotation));
            }

            if ((layer.Flags & GpuLayerDescriptor.FlagPreviousMoment) != 0)
                hash = hash.Add(quantizedPrev);

            var effectCount = Math.Clamp(layer.EffectCount, 0, CompositorProtocol.MaxEffectsPerLayer);
            hash = hash.Add(effectCount);
            if (effectCount > 0)
            {
                ReadOnlySpan<GpuEffectPacket> allEffects = layer.Effects;
                hash = hash.Add(MemoryMarshal.AsBytes(allEffects[..effectCount]));
            }

            if ((layer.Flags & GpuLayerDescriptor.FlagLiquidGlass) != 0 && i < extensions.Length)
                hash = hash.Add(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in extensions[i], 1)));
        }

        // Never return 0 (0 means unhashed/absent).
        return hash.Value == 0 ? 1L : hash.Value;
    }

    private static long ResolveResource(int resourceId, Func<int, long>? resolver) =>
        resourceId < 0 ? -1L : resolver is not null ? resolver(resourceId) : resourceId;
}

/// <summary>Pluggable GDeflate compression codec for <see cref="SmartRenderCache"/> (defaults to native DirectStorage GDeflate).</summary>
public interface IRenderCacheCodec
{
    bool IsAvailable { get; }

    bool TryCompress(ReadOnlySpan<byte> uncompressed, int level, out byte[] compressed, out int compressedLength);

    bool TryDecompress(ReadOnlySpan<byte> compressed, Span<byte> uncompressed);
}

/// <summary>Native DirectStorage GDeflate codec (<c>dstorage.dll</c>), lazy-loaded on first use (never before Frame 1).</summary>
internal sealed class DirectStorageGDeflateCodec : IRenderCacheCodec
{
    public static DirectStorageGDeflateCodec Instance { get; } = new();

    private readonly Lock _gate = new();
    private nint _codec;
    private bool _probed;

    public bool IsAvailable => EnsureCodec() != 0;

    private nint EnsureCodec()
    {
        lock (_gate)
        {
            if (!_probed)
            {
                _probed = true;
                // Strictly 1 thread so background idle baking never starves playback or UI threads.
                _codec = DirectStorageApi.CreateCodec(DStorage.CompressionGDeflate, threads: 1);
            }

            return _codec;
        }
    }

    public bool TryCompress(ReadOnlySpan<byte> uncompressed, int level, out byte[] compressed, out int compressedLength)
    {
        compressed = [];
        compressedLength = 0;
        var codec = EnsureCodec();
        if (codec == 0 || uncompressed.IsEmpty)
            return false;

        lock (_gate)
        {
            var bound = DirectStorageApi.CompressBound(codec, uncompressed.Length);
            if (bound <= 0 || bound > int.MaxValue)
                return false;

            var buffer = new byte[bound];
            if (DirectStorageApi.Compress(codec, uncompressed, buffer, level, out var written) < 0 || written <= 0)
                return false;

            compressed = buffer;
            compressedLength = written;
            return true;
        }
    }

    public bool TryDecompress(ReadOnlySpan<byte> compressed, Span<byte> uncompressed)
    {
        var codec = EnsureCodec();
        if (codec == 0)
            return false;

        lock (_gate)
            return DirectStorageApi.Decompress(codec, compressed, uncompressed, out var written) >= 0 && written == uncompressed.Length;
    }
}

/// <summary>
/// Content-hashed GDeflate NVMe Smart Render Cache engine.
/// <list type="bullet">
/// <item>Stores D3D12 copyable-footprint frame tiles (<c>.hprc</c>) compressed with lightweight GDeflate
/// (<see cref="DStorage.CompressFastest"/>) so <see cref="Storage.Dx12Streamer"/> streams them directly from NVMe into
/// VRAM with zero CPU decompression.</item>
/// <item>Content-hash auto-invalidation: any clip or effect change produces a new hash and immediately flips affected
/// timeline spans out of <see cref="RenderCacheState.Cached"/>.</item>
/// <item>Deterministic disk-budget LRU eviction with configurable cache folder and live <see cref="Configure"/>.</item>
/// <item>O(frames) timeline-bar span status query (<see cref="QuerySpans"/>) and direct <see cref="GpuExport"/> tile
/// reuse (<see cref="TryReadExportFrame"/>).</item>
/// </list>
/// </summary>
public sealed class SmartRenderCache
{
    private sealed class CacheEntry
    {
        public required long ContentHash { get; init; }
        public required string FilePath { get; init; }
        public required RenderCacheTileHeader Header { get; set; }
        public required long FileBytes { get; set; }
        public long LastAccessUtcTicks { get; set; }
        public long AccessOrder { get; set; }
        public long VerifiedTimestamp { get; set; }
    }

    // v6.1.0 audit: a hot-path lookup re-checks a tile's file at most this often (render/UI threads never stat a file every frame).
    private static readonly long VerifyIntervalTicks = System.Diagnostics.Stopwatch.Frequency * 2;

    private sealed class SequenceTracker
    {
        public readonly Dictionary<long, long> FrameHashes = [];
        public readonly Dictionary<long, RenderCacheState> PendingStates = [];
        public long Generation;
    }

    private static readonly long BuildSalt = default(GpuHash).Add("smart-render-cache").Add(
        typeof(SmartRenderCache).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false) is
            [System.Reflection.AssemblyInformationalVersionAttribute version, ..]
            ? version.InformationalVersion
            : typeof(SmartRenderCache).Assembly.ManifestModule.ModuleVersionId.ToString()).Value;

    private readonly Lock _gate = new();
    private readonly Dictionary<long, CacheEntry> _entries = [];
    private readonly Dictionary<long, SequenceTracker> _sequences = [];
    private readonly IRenderCacheCodec _codec;

    private RenderCacheSettings _settings;
    private string _directory;
    private bool _hydrated;
    private Task? _hydration;
    private int _hydrationEpoch;
    private long _totalBytes;
    private long _accessClock;
    private long _evictions;
    private long _invalidations;
    private long _exportHits;
    private long _exportMisses;
    private long _exportBytesReused;

    public SmartRenderCache(RenderCacheSettings? settings = null, IRenderCacheCodec? codec = null)
    {
        _settings = (settings ?? new RenderCacheSettings()).Validate();
        _directory = _settings.ResolveDirectory();
        _codec = codec ?? DirectStorageGDeflateCodec.Instance;
    }

    /// <summary>Raised whenever cached/pending/baking span status changes (timeline bar can repaint).</summary>
    public event Action<long>? StatusChanged;

    public RenderCacheSettings Settings
    {
        get { lock (_gate) return _settings; }
    }

    public string CacheDirectory
    {
        get { lock (_gate) return _directory; }
    }

    public bool CodecAvailable => _codec.IsAvailable;

    public long DiskUsageBytes
    {
        get { WaitForHydration(); lock (_gate) return _totalBytes; }
    }

    public int EntryCount
    {
        get { WaitForHydration(); lock (_gate) return _entries.Count; }
    }

    /// <summary>True once the on-disk tile index has loaded (<see cref="StartHydration"/>).</summary>
    public bool IsHydrated
    {
        get { lock (_gate) return _hydrated; }
    }

    /// <summary>
    /// v6.1.0 audit: true when any tile is indexed. Never blocks: it starts the background disk-index load and answers false until that
    /// lands (a <see cref="StatusChanged"/> with sequence 0 follows when it found tiles).
    /// </summary>
    public bool HasActiveTiles
    {
        get
        {
            lock (_gate)
            {
                _ = StartHydrationLocked();
                return _entries.Count > 0;
            }
        }
    }

    /// <summary>
    /// v6.1.0 audit: starts the disk-index load (every <c>.hprc</c> header) on a pool thread; idempotent. The scan runs outside the
    /// cache lock, so neither the UI thread (timeline sync) nor the render thread (tile lookups) ever waits on directory I/O.
    /// </summary>
    public Task StartHydration()
    {
        lock (_gate)
            return StartHydrationLocked();
    }

    /// <summary>Blocks, outside the cache lock, until the disk index has loaded (background callers, explicit Settings actions, tests).</summary>
    public bool WaitForHydration(int timeoutMilliseconds = 10_000)
    {
        try
        {
            return StartHydration().Wait(timeoutMilliseconds);
        }
        catch (AggregateException)
        {
            return true;
        }
    }

    public long Evictions => Interlocked.Read(ref _evictions);

    public long Invalidations => Interlocked.Read(ref _invalidations);

    public RenderCacheExportStats ExportStats => new(
        Interlocked.Read(ref _exportHits),
        Interlocked.Read(ref _exportMisses),
        Interlocked.Read(ref _exportBytesReused));

    /// <summary>Updates settings (cache directory, disk budget, compression, enable flag) and enforces the new budget immediately.</summary>
    public void Configure(RenderCacheSettings settings)
    {
        var validated = (settings ?? throw new ArgumentNullException(nameof(settings))).Validate();
        var nextDir = validated.ResolveDirectory();
        var changedDir = false;
        lock (_gate)
        {
            changedDir = !string.Equals(_directory, nextDir, StringComparison.OrdinalIgnoreCase);
            _settings = validated;
            if (changedDir)
            {
                _directory = nextDir;
                _entries.Clear();
                _totalBytes = 0;
                _hydrated = false;
                _hydration = null;
                _hydrationEpoch++;
            }
            else if (_hydrated)
            {
                EvictToBudgetLocked();
            }
            else
            {
                _ = StartHydrationLocked(); // the budget is enforced when the background index load lands
            }
        }

        if (changedDir)
            RaiseStatusChanged(0);
    }

    /// <summary>Deterministic file path for <paramref name="contentHash"/> salted with the build version.</summary>
    public string PathOf(long contentHash)
    {
        string dir;
        lock (_gate)
            dir = _directory;
        return PathOf(dir, contentHash);
    }

    private static string PathOf(string directory, long contentHash)
    {
        var salted = default(GpuHash).Add(contentHash).Add(BuildSalt).Value;
        return Path.Combine(directory, salted.ToString("x16", CultureInfo.InvariantCulture) + RenderCacheTile.Extension);
    }

    /// <summary>
    /// Writes a tight-packed frame tile to the NVMe render cache, applying lightweight GDeflate compression when
    /// enabled and worthwhile, then atomically commits the file and enforces <see cref="RenderCacheSettings.DiskBudgetBytes"/>.
    /// </summary>
    public bool TryWriteTile(
        long contentHash,
        int width,
        int height,
        RenderCacheTileFormat format,
        ReadOnlySpan<byte> tightPixels,
        out RenderCacheTileHeader writtenHeader,
        long sequenceId = 0,
        long frameIndex = -1,
        CancellationToken cancellationToken = default)
    {
        writtenHeader = default;
        RenderCacheSettings settings;
        string directory;
        lock (_gate)
        {
            settings = _settings;
            directory = _directory;
            if (!settings.Enabled)
                return false;
        }

        if (RenderCacheTile.HeaderFor(contentHash, width, height, format, sequenceId, frameIndex) is not { } header)
            return false;
        if (tightPixels.Length < header.TightBytes)
            return false;

        cancellationToken.ThrowIfCancellationRequested();

        // Pack into D3D12 copyable-footprint layout so DirectStorage streams straight to VRAM with zero repacking.
        var payload = ArrayPool<byte>.Shared.Rent((int)header.PayloadBytes);
        var temporary = "";
        try
        {
            var payloadSpan = payload.AsSpan(0, (int)header.PayloadBytes);
            RenderCacheTile.ToFootprint(header, tightPixels, payloadSpan);
            var crc = RenderCacheTile.ComputeCrc32(payloadSpan);
            header = header with { PayloadCrc32 = crc, StoredCrc32 = crc };

            cancellationToken.ThrowIfCancellationRequested();

            byte[]? compressedBuffer = null;
            var storedSpan = payloadSpan;
            if (settings.UseGDeflate && _codec.TryCompress(payloadSpan, settings.CompressionLevel, out compressedBuffer, out var written)
                && written > 0 && written < payloadSpan.Length * settings.CompressionRatioThreshold)
            {
                storedSpan = compressedBuffer.AsSpan(0, written);
                header = header with
                {
                    StoredBytes = (uint)written,
                    Compression = DStorage.CompressionGDeflate,
                    StoredCrc32 = RenderCacheTile.ComputeCrc32(storedSpan),
                };
            }

            cancellationToken.ThrowIfCancellationRequested();

            var fileBytes = (long)RenderCacheTile.HeaderBytes + header.StoredBytes;
            if (fileBytes > settings.DiskBudgetBytes)
                return false;

            Directory.CreateDirectory(directory);
            var finalPath = PathOf(directory, contentHash);
            temporary = string.Create(CultureInfo.InvariantCulture, $"{finalPath}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.{Interlocked.Increment(ref _accessClock)}.tmp");

            Span<byte> head = stackalloc byte[RenderCacheTile.HeaderBytes];
            RenderCacheTile.WriteHeader(head, header);

            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.SequentialScan))
            {
                stream.Write(head);
                stream.Write(storedSpan);
            }

            if (cancellationToken.IsCancellationRequested)
                return false;

            File.Move(temporary, finalPath, overwrite: true);
            temporary = "";

            lock (_gate)
            {
                if (!string.Equals(_directory, directory, StringComparison.OrdinalIgnoreCase))
                    return false;
                EnsureHydratedLocked();
                var nowTicks = DateTime.UtcNow.Ticks;
                var order = Interlocked.Increment(ref _accessClock);
                if (_entries.TryGetValue(contentHash, out var existing))
                {
                    _totalBytes -= existing.FileBytes;
                    existing.Header = header;
                    existing.FileBytes = fileBytes;
                    existing.LastAccessUtcTicks = nowTicks;
                    existing.AccessOrder = order;
                }
                else
                {
                    _entries[contentHash] = new CacheEntry
                    {
                        ContentHash = contentHash,
                        FilePath = finalPath,
                        Header = header,
                        FileBytes = fileBytes,
                        LastAccessUtcTicks = nowTicks,
                        AccessOrder = order,
                    };
                }

                _totalBytes += fileBytes;
                if (sequenceId != 0 && frameIndex >= 0 && _sequences.TryGetValue(sequenceId, out var seq))
                {
                    if (seq.FrameHashes.TryGetValue(frameIndex, out var current) && current == contentHash)
                        seq.PendingStates.Remove(frameIndex);
                }

                EvictToBudgetLocked(keepHash: contentHash);
            }

            writtenHeader = header;
            if (sequenceId != 0)
                RaiseStatusChanged(sequenceId);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OutOfMemoryException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
            if (temporary.Length > 0)
                TryDeleteFile(temporary);
        }
    }

    /// <summary>True when a valid tile matching <paramref name="contentHash"/> and shape is currently on disk.</summary>
    public bool HasTile(long contentHash, int width, int height, RenderCacheTileFormat format, out RenderCacheTileHeader header) =>
        TryGetStreamableTile(contentHash, width, height, format, out _, out header);

    /// <summary>
    /// Resolves an on-disk tile for zero-CPU DirectStorage streaming (<see cref="Storage.Dx12Streamer"/>) and marks
    /// it recently used for LRU retention.
    /// </summary>
    public bool TryGetStreamableTile(
        long contentHash,
        int width,
        int height,
        RenderCacheTileFormat format,
        out string filePath,
        out RenderCacheTileHeader header)
    {
        filePath = "";
        header = default;
        if (contentHash == 0)
            return false;

        lock (_gate)
        {
            if (!_settings.Enabled)
                return false;
            EnsureHydratedLocked();
            if (!_entries.TryGetValue(contentHash, out var entry))
                return false;
            if (!RenderCacheTile.Matches(entry.Header, contentHash, width, height, format))
                return false;

            // v6.1.0 audit: at most one stat per tile every 2 s (a tile deleted behind the cache streams nothing and is evicted then).
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now - entry.VerifiedTimestamp >= VerifyIntervalTicks)
            {
                if (!File.Exists(entry.FilePath))
                {
                    RemoveEntryLocked(contentHash);
                    return false;
                }

                entry.VerifiedTimestamp = now;
            }

            TouchLocked(entry);
            filePath = entry.FilePath;
            header = entry.Header;
            return true;
        }
    }

    /// <summary>
    /// Reads and decompresses a cached tile back into tight pixels (for CPU verification, fallback read, or direct
    /// <see cref="GpuExport"/> tile reuse). Verifies CRC32 integrity; corrupt tiles are automatically evicted.
    /// </summary>
    public bool TryReadTile(
        long contentHash,
        int width,
        int height,
        RenderCacheTileFormat format,
        Span<byte> tightDestination,
        out RenderCacheTileHeader header)
    {
        header = default;
        if (!TryGetStreamableTile(contentHash, width, height, format, out var path, out var expected))
            return false;
        if (tightDestination.Length < expected.TightBytes)
            return false;

        var payloadBuf = ArrayPool<byte>.Shared.Rent((int)expected.PayloadBytes);
        byte[]? storedBuf = null;
        var corrupt = false;
        try
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, FileOptions.SequentialScan))
            {
                Span<byte> head = stackalloc byte[RenderCacheTile.HeaderBytes];
                if (file.Length < RenderCacheTile.HeaderBytes + (long)expected.StoredBytes
                    || file.ReadAtLeast(head, RenderCacheTile.HeaderBytes, throwOnEndOfStream: false) < RenderCacheTile.HeaderBytes)
                {
                    corrupt = true;
                }
                else if (RenderCacheTile.ReadHeader(head) is not { } read || !RenderCacheTile.Matches(read, contentHash, width, height, format))
                {
                    corrupt = true;
                }
                else
                {
                    var payloadSpan = payloadBuf.AsSpan(0, (int)read.PayloadBytes);
                    if (read.IsCompressed)
                    {
                        storedBuf = ArrayPool<byte>.Shared.Rent((int)read.StoredBytes);
                        var storedSpan = storedBuf.AsSpan(0, (int)read.StoredBytes);
                        // Verify on-disk StoredCrc32 BEFORE passing compressed bytes into native GDeflate decompression.
                        if (file.ReadAtLeast(storedSpan, storedSpan.Length, throwOnEndOfStream: false) != storedSpan.Length
                            || (read.StoredCrc32 != 0 && RenderCacheTile.ComputeCrc32(storedSpan) != read.StoredCrc32)
                            || !_codec.TryDecompress(storedSpan, payloadSpan))
                        {
                            corrupt = true;
                        }
                    }
                    else if (file.ReadAtLeast(payloadSpan, payloadSpan.Length, throwOnEndOfStream: false) != payloadSpan.Length)
                    {
                        corrupt = true;
                    }

                    if (!corrupt && read.PayloadCrc32 != 0 && RenderCacheTile.ComputeCrc32(payloadSpan) != read.PayloadCrc32)
                        corrupt = true;

                    if (!corrupt)
                    {
                        RenderCacheTile.FromFootprint(read, payloadSpan, tightDestination);
                        header = read;
                        return true;
                    }
                }
            }

            if (corrupt)
                InvalidateHash(contentHash);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OutOfMemoryException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payloadBuf);
            if (storedBuf is not null)
                ArrayPool<byte>.Shared.Return(storedBuf);
        }
    }

    /// <summary>
    /// Direct <see cref="GpuExport"/> tile reuse API: attempts to satisfy an export frame directly from the NVMe
    /// Smart Render Cache without GPU re-rendering, recording hit/miss/bytes-reused counters.
    /// </summary>
    public bool TryReadExportFrame(
        long contentHash,
        int width,
        int height,
        RenderCacheTileFormat exportFormat,
        Span<byte> exportBuffer,
        out RenderCacheTileHeader header)
    {
        if (TryReadTile(contentHash, width, height, exportFormat, exportBuffer, out header))
        {
            Interlocked.Increment(ref _exportHits);
            Interlocked.Add(ref _exportBytesReused, header.TightBytes);
            return true;
        }

        Interlocked.Increment(ref _exportMisses);
        return false;
    }

    /// <summary>Decompresses a raw stored GDeflate payload into <paramref name="uncompressed"/> (used by CopyQueue fallback).</summary>
    internal bool DecompressPayload(ReadOnlySpan<byte> stored, Span<byte> uncompressed) => _codec.TryDecompress(stored, uncompressed);

    // ----- Content-hash timeline tracking, auto-invalidation & timeline bar status query API -----

    /// <summary>
    /// Registers or updates the expected content hashes for a sequence's frames. Any frame whose hash changed due to
    /// a clip or effect edit is auto-invalidated (immediately transitioning out of <see cref="RenderCacheState.Cached"/>
    /// unless the new hash already exists on disk). Returns the number of invalidated frames.
    /// </summary>
    public int UpdateSequenceFrames(long sequenceId, ReadOnlySpan<(long FrameIndex, long ContentHash)> frames, bool pruneOrphanedTiles = false)
    {
        if (sequenceId == 0)
            return 0;

        var invalidated = 0;
        List<long>? orphanCandidates = pruneOrphanedTiles ? [] : null;
        lock (_gate)
        {
            EnsureHydratedLocked();
            var tracker = GetOrAddSequenceLocked(sequenceId);
            foreach (var (frameIndex, newHash) in frames)
            {
                if (frameIndex < 0)
                    continue;
                if (tracker.FrameHashes.TryGetValue(frameIndex, out var oldHash) && oldHash != newHash)
                {
                    invalidated++;
                    tracker.PendingStates.Remove(frameIndex);
                    orphanCandidates?.Add(oldHash);
                }

                if (newHash == 0)
                    tracker.FrameHashes.Remove(frameIndex);
                else
                    tracker.FrameHashes[frameIndex] = newHash;
            }

            if (invalidated > 0)
            {
                tracker.Generation++;
                Interlocked.Add(ref _invalidations, invalidated);
            }

            if (orphanCandidates is { Count: > 0 })
            {
                foreach (var hash in orphanCandidates)
                {
                    if (!IsHashReferencedLocked(hash))
                        DeleteHashLocked(hash);
                }
            }
        }

        if (invalidated > 0)
            RaiseStatusChanged(sequenceId);
        return invalidated;
    }

    /// <summary>Marks a frame's background bake state (<see cref="RenderCacheState.Pending"/> or <see cref="RenderCacheState.Baking"/>).</summary>
    internal void SetFrameBakeState(long sequenceId, long frameIndex, long contentHash, RenderCacheState state)
    {
        if (sequenceId == 0 || frameIndex < 0)
            return;

        bool changed;
        lock (_gate)
            changed = SetFrameBakeStateLocked(GetOrAddSequenceLocked(sequenceId), frameIndex, contentHash, state);

        if (changed)
            RaiseStatusChanged(sequenceId);
    }

    /// <summary>
    /// v6.1.0 audit (21.5 s edit freeze): marks a whole batch of frames (<see cref="SmartRenderCacheBaker.EnqueueRange"/>,
    /// <see cref="SmartRenderCacheBaker.InvalidateSequence"/>) under ONE lock and raises <see cref="StatusChanged"/> ONCE for the batch,
    /// never once per frame. Returns the frames whose state changed.
    /// </summary>
    internal int SetFrameBakeStates(long sequenceId, ReadOnlySpan<(long FrameIndex, long ContentHash)> frames, RenderCacheState state)
    {
        if (sequenceId == 0 || frames.IsEmpty)
            return 0;

        var changed = 0;
        lock (_gate)
        {
            var tracker = GetOrAddSequenceLocked(sequenceId);
            foreach (var (frameIndex, contentHash) in frames)
            {
                if (frameIndex >= 0 && SetFrameBakeStateLocked(tracker, frameIndex, contentHash, state))
                    changed++;
            }
        }

        if (changed > 0)
            RaiseStatusChanged(sequenceId);
        return changed;
    }

    /// <summary>Lock-held, event-free lookup of the in-memory index (no file stat, no LRU touch): the baker's enqueue filter.</summary>
    internal bool HasIndexedTile(long contentHash, int width, int height, RenderCacheTileFormat format)
    {
        lock (_gate)
            return _settings.Enabled && _entries.TryGetValue(contentHash, out var entry) && RenderCacheTile.Matches(entry.Header, contentHash, width, height, format);
    }

    private static bool SetFrameBakeStateLocked(SequenceTracker tracker, long frameIndex, long contentHash, RenderCacheState state)
    {
        if (contentHash != 0)
            tracker.FrameHashes[frameIndex] = contentHash;

        if (state is RenderCacheState.Pending or RenderCacheState.Baking)
        {
            if (tracker.PendingStates.TryGetValue(frameIndex, out var prev) && prev == state)
                return false;
            tracker.PendingStates[frameIndex] = state;
            return true;
        }

        return tracker.PendingStates.Remove(frameIndex);
    }

    /// <summary>Current frame cache status for a single timeline frame.</summary>
    public RenderCacheState GetFrameState(long sequenceId, long frameIndex)
    {
        lock (_gate)
        {
            EnsureHydratedLocked();
            return GetFrameStateLocked(sequenceId, frameIndex);
        }
    }

    /// <summary>
    /// Queries coalesced cache status spans across <c>[startFrame, endFrame)</c> for the timeline bar to render
    /// cached vs pending vs baking vs uncached segments with zero disk I/O.
    /// </summary>
    public void QuerySpans(long sequenceId, long startFrame, long endFrame, double fps, List<RenderCacheSpan> into)
    {
        into.Clear();
        if (endFrame <= startFrame || !(fps > 0) || !double.IsFinite(fps))
            return;

        lock (_gate)
        {
            EnsureHydratedLocked();
            var runStart = startFrame;
            var runState = GetFrameStateLocked(sequenceId, startFrame);
            for (var f = startFrame + 1; f < endFrame; f++)
            {
                var state = GetFrameStateLocked(sequenceId, f);
                if (state == runState)
                    continue;
                into.Add(new RenderCacheSpan(runStart, f, runStart / fps, f / fps, runState));
                runStart = f;
                runState = state;
            }

            into.Add(new RenderCacheSpan(runStart, endFrame, runStart / fps, endFrame / fps, runState));
        }
    }

    /// <summary>Convenience allocation wrapper over <see cref="QuerySpans(long, long, long, double, List{RenderCacheSpan})"/>.</summary>
    public IReadOnlyList<RenderCacheSpan> QuerySpans(long sequenceId, long startFrame, long endFrame, double fps)
    {
        var list = new List<RenderCacheSpan>();
        QuerySpans(sequenceId, startFrame, endFrame, fps, list);
        return list;
    }

    /// <summary>Aggregate coverage and disk budget summary for <paramref name="sequenceId"/> over <c>[0, totalFrames)</c>.</summary>
    public RenderCacheSummary GetSummary(long sequenceId, long totalFrames)
    {
        int cached = 0, pending = 0, baking = 0, uncached = 0;
        long diskBytes, budgetBytes;
        int tileCount;
        lock (_gate)
        {
            EnsureHydratedLocked();
            for (var f = 0L; f < totalFrames; f++)
            {
                switch (GetFrameStateLocked(sequenceId, f))
                {
                    case RenderCacheState.Cached: cached++; break;
                    case RenderCacheState.Pending: pending++; break;
                    case RenderCacheState.Baking: baking++; break;
                    default: uncached++; break;
                }
            }

            diskBytes = _totalBytes;
            budgetBytes = _settings.DiskBudgetBytes;
            tileCount = _entries.Count;
        }

        return new RenderCacheSummary(cached, pending, baking, uncached, diskBytes, budgetBytes, tileCount, Evictions, Invalidations);
    }

    /// <summary>Removes one content hash from memory and disk.</summary>
    public bool InvalidateHash(long contentHash)
    {
        if (contentHash == 0)
            return false;

        bool removed;
        lock (_gate)
        {
            EnsureHydratedLocked();
            removed = DeleteHashLocked(contentHash);
        }

        if (removed)
        {
            Interlocked.Increment(ref _invalidations);
            RaiseStatusChanged(0);
        }

        return removed;
    }

    /// <summary>Explicitly invalidates a frame range on <paramref name="sequenceId"/> (e.g. ripple edit or effect reset).</summary>
    public int InvalidateFrameRange(long sequenceId, long startFrame, long endFrame, bool deleteDiskTiles = false)
    {
        if (sequenceId == 0 || endFrame <= startFrame)
            return 0;

        var removed = 0;
        lock (_gate)
        {
            EnsureHydratedLocked();
            if (!_sequences.TryGetValue(sequenceId, out var tracker))
                return 0;

            for (var f = startFrame; f < endFrame; f++)
            {
                var hadPending = tracker.PendingStates.Remove(f);
                if (tracker.FrameHashes.Remove(f, out var oldHash))
                {
                    removed++;
                    if (deleteDiskTiles && !IsHashReferencedLocked(oldHash))
                        DeleteHashLocked(oldHash);
                }
                else if (hadPending)
                {
                    removed++;
                }
            }

            if (removed > 0)
            {
                tracker.Generation++;
                Interlocked.Add(ref _invalidations, removed);
            }
        }

        if (removed > 0)
            RaiseStatusChanged(sequenceId);
        return removed;
    }

    /// <summary>Deletes least-recently-used tiles until on-disk usage is at or below <see cref="RenderCacheSettings.DiskBudgetBytes"/>.</summary>
    public int Prune()
    {
        int evicted;
        WaitForHydration();
        lock (_gate)
            evicted = EvictToBudgetLocked();

        if (evicted > 0)
            RaiseStatusChanged(0);
        return evicted;
    }

    /// <summary>Clears all cached render tiles from disk and resets in-memory state.</summary>
    public void Clear()
    {
        WaitForHydration();
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
                TryDeleteFile(entry.FilePath);
            _entries.Clear();
            _totalBytes = 0;
            foreach (var seq in _sequences.Values)
            {
                seq.PendingStates.Clear();
                seq.Generation++;
            }
        }

        RaiseStatusChanged(0);
    }

    // ----- Internals (caller holds _gate) -----

    private SequenceTracker GetOrAddSequenceLocked(long sequenceId)
    {
        if (!_sequences.TryGetValue(sequenceId, out var tracker))
        {
            tracker = new SequenceTracker();
            _sequences[sequenceId] = tracker;
        }

        return tracker;
    }

    private RenderCacheState GetFrameStateLocked(long sequenceId, long frameIndex)
    {
        if (!_sequences.TryGetValue(sequenceId, out var tracker))
            return RenderCacheState.Uncached;

        if (tracker.FrameHashes.TryGetValue(frameIndex, out var hash) && _entries.ContainsKey(hash))
            return RenderCacheState.Cached;

        return tracker.PendingStates.TryGetValue(frameIndex, out var pending) ? pending : RenderCacheState.Uncached;
    }

    private bool IsHashReferencedLocked(long contentHash)
    {
        foreach (var seq in _sequences.Values)
        {
            foreach (var hash in seq.FrameHashes.Values)
            {
                if (hash == contentHash)
                    return true;
            }
        }

        return false;
    }

    private void TouchLocked(CacheEntry entry)
    {
        var now = DateTime.UtcNow.Ticks;
        entry.AccessOrder = Interlocked.Increment(ref _accessClock);
        // Throttle NTFS metadata write to avoid disk churn on rapid playback reads.
        if (now - entry.LastAccessUtcTicks >= TimeSpan.TicksPerSecond * 10)
        {
            entry.LastAccessUtcTicks = now;
            // v6.1.0 audit: the NTFS metadata write runs on a pool thread, never on the render thread under the cache lock.
            ThreadPool.UnsafeQueueUserWorkItem(static touch =>
            {
                try
                {
                    File.SetLastWriteTimeUtc(touch.Path, new DateTime(touch.Ticks, DateTimeKind.Utc));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }, (Path: entry.FilePath, Ticks: now), preferLocal: false);
        }
        else
        {
            entry.LastAccessUtcTicks = now;
        }
    }

    private int EvictToBudgetLocked(long keepHash = 0)
    {
        var budget = _settings.DiskBudgetBytes;
        if (_totalBytes <= budget || _entries.Count == 0)
            return 0;

        var ordered = new List<CacheEntry>(_entries.Count);
        foreach (var entry in _entries.Values)
        {
            if (entry.ContentHash != keepHash)
                ordered.Add(entry);
        }

        ordered.Sort(static (a, b) => a.AccessOrder.CompareTo(b.AccessOrder));

        var evicted = 0;
        foreach (var victim in ordered)
        {
            if (_totalBytes <= budget)
                break;
            if (DeleteHashLocked(victim.ContentHash))
                evicted++;
        }

        if (evicted > 0)
            Interlocked.Add(ref _evictions, evicted);
        return evicted;
    }

    private bool DeleteHashLocked(long contentHash)
    {
        if (!_entries.TryGetValue(contentHash, out var entry))
            return false;
        RemoveEntryLocked(contentHash);
        TryDeleteFile(entry.FilePath);
        return true;
    }

    private void RemoveEntryLocked(long contentHash)
    {
        if (_entries.Remove(contentHash, out var entry))
            _totalBytes = Math.Max(0, _totalBytes - entry.FileBytes);
    }

    // v6.1.0 audit: never scans on the calling thread; a lookup before the index lands is a miss (the bar repaints when it lands).
    private void EnsureHydratedLocked() => _ = StartHydrationLocked();

    private Task StartHydrationLocked()
    {
        if (_hydrated)
            return Task.CompletedTask;
        if (_hydration is { } running)
            return running;
        var (directory, epoch) = (_directory, _hydrationEpoch);
        return _hydration = Task.Run(() => Hydrate(directory, epoch));
    }

    private void Hydrate(string directory, int epoch)
    {
        List<CacheEntry> scanned;
        try
        {
            scanned = ScanDirectory(directory);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write("SmartRenderCache disk index load failed", ex);
            scanned = [];
        }

        var added = 0;
        lock (_gate)
        {
            if (epoch != _hydrationEpoch)
                return; // the directory moved (Configure) while scanning: that one's own load replaces this

            // Older than anything indexed this session: negative LRU order, so a session's own tiles are evicted last.
            for (var i = 0; i < scanned.Count; i++)
            {
                var entry = scanned[i];
                entry.AccessOrder = i - (long)scanned.Count;
                if (!_entries.TryAdd(entry.ContentHash, entry))
                    continue; // written (or invalidated and rewritten) while the scan ran: the live entry wins
                _totalBytes += entry.FileBytes;
                added++;
            }

            _hydrated = true;
            _hydration = null;
            EvictToBudgetLocked();
        }

        if (added > 0)
            RaiseStatusChanged(0);
    }

    private List<CacheEntry> ScanDirectory(string directory)
    {
        var scanned = new List<CacheEntry>();
        if (!Directory.Exists(directory))
            return scanned;

        try
        {
            var files = new DirectoryInfo(directory).GetFiles("*" + RenderCacheTile.Extension);
            Array.Sort(files, static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            Span<byte> head = stackalloc byte[RenderCacheTile.HeaderBytes];
            foreach (var info in files)
            {
                try
                {
                    if (info.Length < RenderCacheTile.HeaderBytes)
                        continue;
                    using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, RenderCacheTile.HeaderBytes, FileOptions.None);
                    if (stream.ReadAtLeast(head, RenderCacheTile.HeaderBytes, throwOnEndOfStream: false) < RenderCacheTile.HeaderBytes)
                        continue;
                    if (RenderCacheTile.ReadHeader(head) is not { } header)
                        continue;
                    if (info.Length < RenderCacheTile.HeaderBytes + (long)header.StoredBytes)
                        continue;
                    if (!string.Equals(PathOf(directory, header.ContentHash), info.FullName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    scanned.Add(new CacheEntry
                    {
                        ContentHash = header.ContentHash,
                        FilePath = info.FullName,
                        Header = header,
                        FileBytes = info.Length,
                        LastAccessUtcTicks = info.LastWriteTimeUtc.Ticks,
                        VerifiedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp(),
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return scanned;
    }

    private void RaiseStatusChanged(long sequenceId)
    {
        try
        {
            StatusChanged?.Invoke(sequenceId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write("SmartRenderCache status listener failed", ex);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
