using System.Buffers.Binary;
using System.IO;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.Storage;

// ----- GPU packs: resource-table textures on disk, laid out for a straight NVMe -> VRAM DirectStorage request -----
//
// A pack (<cache>\gpu-packs\<content hash>.hpk) holds one texture the editor hands the compositor (a baked mask, a .cube LUT, a still
// read from a picture file): a 512-byte header, then the pixels in the D3D12 copyable-footprint layout of a single-mip texture (rows
// padded to 256 bytes, the last row unpadded: GetCopyableFootprints' TotalBytes), stored as-is or GDeflate-compressed by DirectStorage's
// codec. The worker's Dx12Streamer streams that payload into a COMMON texture with one DSTORAGE_REQUEST (GPU decompression where the
// device offers it); the editor's broker reads a pack back instead of re-baking (a Game Preset's masks, a project's LUTs on the next
// start). The file name is the content hash, and the hash covers what made the pixels (recipe, or file path, length and write time), so
// a changed source makes a new pack and a stale one is never read; the header repeats hash, kind and size, so a pack is accepted only
// when every field matches the request (generation-safe across crashes, partial writes and hash reuse).

/// <summary>The fixed header of a <see cref="GpuPack"/> (little-endian, 512 bytes with the payload after it).</summary>
internal readonly record struct GpuPackHeader(
    GpuResourceKind Kind, int Width, int Height, int Depth, uint Format, int BytesPerPixel, uint RowPitch, long ContentHash,
    uint PayloadBytes, uint StoredBytes, byte Compression)
{
    /// <summary>The bytes of one row of pixels (no padding).</summary>
    public int RowBytes => Width * BytesPerPixel;

    /// <summary>Rows in the payload: every row of every depth slice.</summary>
    public int Rows => Height * Depth;

    public bool IsVolume => Kind == GpuResourceKind.Lut3D;
}

/// <summary>Pack layout, writing and reading (both processes; no D3D12 needed).</summary>
internal static class GpuPack
{
    public const int HeaderBytes = 512;
    public const string Extension = ".hpk";
    private const ulong Magic = 0x3130_4B41_5047_5048; // "HPGPAK01"
    private const int Version = 1;

    /// <summary>D3D12_TEXTURE_DATA_PITCH_ALIGNMENT.</summary>
    public const int PitchAlignment = 256;

    /// <summary>Packs below this size are not worth a file (a tone curve is rebuilt from text faster than it is read).</summary>
    public const int SmallestPayload = 64 * 1024;

    /// <summary>The DXGI format and bytes per pixel of a resource kind (Dxgi12Format numbers).</summary>
    public static (uint Format, int BytesPerPixel) FormatOf(GpuResourceKind kind) => kind switch
    {
        GpuResourceKind.Lut3D or GpuResourceKind.Curve1D => (Dxgi12Format.R32G32B32A32Float, 16),
        _ => (Dxgi12Format.B8G8R8A8Unorm, 4),
    };

    /// <summary>The 256-byte-aligned row pitch of a footprint.</summary>
    public static uint RowPitchOf(int rowBytes) => (uint)((rowBytes + PitchAlignment - 1) & ~(PitchAlignment - 1));

    /// <summary>GetCopyableFootprints' TotalBytes of a single-mip texture: every row padded to the pitch except the very last.</summary>
    public static long FootprintBytes(int rowBytes, int rows) => rows <= 0 ? 0 : (long)RowPitchOf(rowBytes) * (rows - 1) + rowBytes;

    /// <summary>The header a texture of this kind and size gets (before compression: StoredBytes = PayloadBytes, Compression none).</summary>
    public static GpuPackHeader? HeaderFor(GpuResourceKind kind, int width, int height, int depth, long contentHash)
    {
        if (CompositorClient.ResourceBytes(kind, width, height, depth) <= 0)
            return null;
        var (format, bytesPerPixel) = FormatOf(kind);
        var payload = FootprintBytes(width * bytesPerPixel, height * Math.Max(depth, 1));
        if (payload is <= 0 or > int.MaxValue)
            return null;
        return new GpuPackHeader(kind, width, height, Math.Max(depth, 1), format, bytesPerPixel, RowPitchOf(width * bytesPerPixel), contentHash,
            (uint)payload, (uint)payload, DStorage.CompressionNone);
    }

    /// <summary>Tight pixels (rows packed, as CompositorClient.SetResource takes them) into the footprint layout.</summary>
    public static byte[] ToFootprint(in GpuPackHeader header, ReadOnlySpan<byte> tight)
    {
        var payload = new byte[header.PayloadBytes];
        var (rowBytes, pitch) = (header.RowBytes, (int)header.RowPitch);
        for (var row = 0; row < header.Rows; row++)
            tight.Slice(row * rowBytes, rowBytes).CopyTo(payload.AsSpan(row * pitch, rowBytes));
        return payload;
    }

    /// <summary>The footprint layout back to tight pixels.</summary>
    public static byte[] FromFootprint(in GpuPackHeader header, ReadOnlySpan<byte> payload)
    {
        var (rowBytes, pitch) = (header.RowBytes, (int)header.RowPitch);
        var tight = new byte[(long)rowBytes * header.Rows];
        for (var row = 0; row < header.Rows; row++)
            payload.Slice(row * pitch, rowBytes).CopyTo(tight.AsSpan(row * rowBytes, rowBytes));
        return tight;
    }

    public static void WriteHeader(Span<byte> into, in GpuPackHeader header)
    {
        into[..HeaderBytes].Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(into, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(into[8..], Version);
        BinaryPrimitives.WriteInt32LittleEndian(into[12..], (int)header.Kind);
        BinaryPrimitives.WriteInt32LittleEndian(into[16..], header.Width);
        BinaryPrimitives.WriteInt32LittleEndian(into[20..], header.Height);
        BinaryPrimitives.WriteInt32LittleEndian(into[24..], header.Depth);
        BinaryPrimitives.WriteUInt32LittleEndian(into[28..], header.Format);
        BinaryPrimitives.WriteInt32LittleEndian(into[32..], header.BytesPerPixel);
        BinaryPrimitives.WriteUInt32LittleEndian(into[36..], header.RowPitch);
        BinaryPrimitives.WriteInt64LittleEndian(into[40..], header.ContentHash);
        BinaryPrimitives.WriteUInt32LittleEndian(into[48..], header.PayloadBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(into[52..], header.StoredBytes);
        into[56] = header.Compression;
    }

    /// <summary>The header of a pack, or null when it is not one (magic, version, sizes or layout inconsistent).</summary>
    public static GpuPackHeader? ReadHeader(ReadOnlySpan<byte> from)
    {
        if (from.Length < HeaderBytes || BinaryPrimitives.ReadUInt64LittleEndian(from) != Magic || BinaryPrimitives.ReadInt32LittleEndian(from[8..]) != Version)
            return null;
        var header = new GpuPackHeader(
            (GpuResourceKind)BinaryPrimitives.ReadInt32LittleEndian(from[12..]),
            BinaryPrimitives.ReadInt32LittleEndian(from[16..]),
            BinaryPrimitives.ReadInt32LittleEndian(from[20..]),
            BinaryPrimitives.ReadInt32LittleEndian(from[24..]),
            BinaryPrimitives.ReadUInt32LittleEndian(from[28..]),
            BinaryPrimitives.ReadInt32LittleEndian(from[32..]),
            BinaryPrimitives.ReadUInt32LittleEndian(from[36..]),
            BinaryPrimitives.ReadInt64LittleEndian(from[40..]),
            BinaryPrimitives.ReadUInt32LittleEndian(from[48..]),
            BinaryPrimitives.ReadUInt32LittleEndian(from[52..]),
            from[56]);
        var expected = HeaderFor(header.Kind, header.Width, header.Height, header.Depth, header.ContentHash);
        if (expected is not { } shape || shape.Format != header.Format || shape.BytesPerPixel != header.BytesPerPixel || shape.RowPitch != header.RowPitch ||
            shape.PayloadBytes != header.PayloadBytes || header.StoredBytes == 0 || header.Compression > DStorage.CompressionGDeflate ||
            (header.Compression == DStorage.CompressionNone && header.StoredBytes != header.PayloadBytes))
            return null;
        return header;
    }

    /// <summary>True when <paramref name="header"/> is the pack a request for this content, kind and size expects.</summary>
    public static bool Matches(in GpuPackHeader header, long contentHash, GpuResourceKind kind, int width, int height, int depth) =>
        header.ContentHash == contentHash && header.Kind == kind && header.Width == width && header.Height == height && header.Depth == Math.Max(depth, 1);
}

/// <summary>
/// The pack folder: write-behind of baked textures and read-back by content hash. Thread-safe; every failure (disk full, a pack another
/// process is replacing, a codec missing) is a miss, never an exception, so the caller simply bakes or uploads as before.
/// </summary>
internal static class GpuPackStore
{
    /// <summary>The folder's budget; the oldest packs go once it is exceeded (checked every <see cref="PruneEvery"/> writes).</summary>
    public const long Budget = 1L << 30;

    private const int PruneEvery = 32;

    private static readonly object CodecGate = new();
    private static nint _codec;
    private static bool _codecTried;
    private static int _writes;

    /// <summary>Overrides the folder (goldens: a throwaway directory); null is the data folder's cache.</summary>
    public static string? FolderOverride { get; set; }

    public static string Folder => FolderOverride ?? Path.Combine(AppPaths.Cache, "gpu-packs");

    /// <summary>Set to false to keep packs uncompressed (DirectStorage then streams them straight; no codec is loaded).</summary>
    public static bool Compress { get; set; } = Environment.GetEnvironmentVariable("HANDPEG_GPU_PACK_COMPRESS") != "0";

    /// <summary>
    /// The pack of a content hash. The name is salted with the build (its informational version carries the commit), so a build whose bake
    /// differs never reads an older build's pixels for the same recipe; both processes are one build and agree on it.
    /// </summary>
    public static string PathOf(long contentHash) =>
        Path.Combine(Folder, default(Services.Gpu.GpuHash).Add(contentHash).Add(BuildSalt).Value.ToString("x16", System.Globalization.CultureInfo.InvariantCulture) + GpuPack.Extension);

    private static readonly long BuildSalt = default(Services.Gpu.GpuHash).Add("gpu-pack").Add(
        typeof(GpuPack).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false) is [System.Reflection.AssemblyInformationalVersionAttribute version, ..]
            ? version.InformationalVersion
            : typeof(GpuPack).Assembly.ManifestModule.ModuleVersionId.ToString()).Value;

    /// <summary>True when a pack for this content, kind and size is on disk (header checked; the payload is not read).</summary>
    public static bool Has(long contentHash, GpuResourceKind kind, int width, int height, int depth, out GpuPackHeader header)
    {
        header = default;
        try
        {
            var path = PathOf(contentHash);
            if (!File.Exists(path))
                return false;
            Span<byte> bytes = stackalloc byte[GpuPack.HeaderBytes];
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.None);
            if (file.Length < GpuPack.HeaderBytes || file.ReadAtLeast(bytes, GpuPack.HeaderBytes, throwOnEndOfStream: false) < GpuPack.HeaderBytes)
                return false;
            if (GpuPack.ReadHeader(bytes) is not { } read || !GpuPack.Matches(read, contentHash, kind, width, height, depth) ||
                file.Length < GpuPack.HeaderBytes + (long)read.StoredBytes)
                return false;
            header = read;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The first pack of this content in the folder, whatever its size: (header, tight pixels) or null. A mask's content hash already names
    /// its size, a LUT's or still's file decides it, so the caller learns the size from the pack.
    /// </summary>
    public static (GpuPackHeader Header, byte[] Pixels)? Read(long contentHash, GpuResourceKind kind)
    {
        try
        {
            var path = PathOf(contentHash);
            if (!File.Exists(path))
                return null;
            var bytes = File.ReadAllBytes(path);
            if (GpuPack.ReadHeader(bytes) is not { } header || header.ContentHash != contentHash || header.Kind != kind ||
                bytes.Length < GpuPack.HeaderBytes + (long)header.StoredBytes)
                return null;
            var stored = bytes.AsSpan(GpuPack.HeaderBytes, (int)header.StoredBytes);
            byte[] payload;
            if (header.Compression == DStorage.CompressionGDeflate)
            {
                payload = new byte[header.PayloadBytes];
                if (!Decompress(stored, payload))
                {
                    // Corrupt, or no codec in this process: forget it so the next bake writes one this process can read.
                    Forget(contentHash);
                    return null;
                }
            }
            else
            {
                payload = stored.ToArray();
            }

            Touch(path);
            return (header, GpuPack.FromFootprint(header, payload));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes a pack of tight pixels (atomically: a temporary file moved over the name) unless an identical one is there. False when it was
    /// not written (too small to be worth it, the folder unwritable).
    /// </summary>
    public static bool Write(long contentHash, GpuResourceKind kind, int width, int height, int depth, ReadOnlySpan<byte> tight)
    {
        if (GpuPack.HeaderFor(kind, width, height, depth, contentHash) is not { } header || header.PayloadBytes < GpuPack.SmallestPayload ||
            tight.Length < (long)header.RowBytes * header.Rows)
            return false;
        if (Has(contentHash, kind, width, height, depth, out _))
            return true;

        var temporary = "";
        try
        {
            var payload = GpuPack.ToFootprint(header, tight);
            var stored = payload;
            var storedBytes = payload.Length;
            if (Compress && Codec() is var codec && codec != 0)
            {
                lock (CodecGate)
                {
                    var room = new byte[DirectStorageApi.CompressBound(codec, payload.Length)];
                    if (DirectStorageApi.Compress(codec, payload, room, DStorage.CompressDefault, out var written) >= 0 && written > 0 && written < payload.Length * 9L / 10)
                        (stored, storedBytes, header) = (room, written, header with { StoredBytes = (uint)written, Compression = DStorage.CompressionGDeflate });
                }
            }

            Directory.CreateDirectory(Folder);
            var path = PathOf(contentHash);
            temporary = path + "." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".tmp";
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.SequentialScan))
            {
                var head = new byte[GpuPack.HeaderBytes];
                GpuPack.WriteHeader(head, header);
                file.Write(head);
                file.Write(stored, 0, storedBytes);
            }

            File.Move(temporary, path, overwrite: true);
            temporary = "";
            if (Interlocked.Increment(ref _writes) % PruneEvery == 0)
                Prune();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OutOfMemoryException)
        {
            return false;
        }
        finally
        {
            if (temporary.Length > 0)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    /// <summary>Removes a pack (its content failed to load from it: the next bake writes a fresh one).</summary>
    public static void Forget(long contentHash)
    {
        try
        {
            File.Delete(PathOf(contentHash));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>GDeflate decompression on the CPU (the editor's read-back, and the worker's copy-queue path); false without the codec.</summary>
    public static bool Decompress(ReadOnlySpan<byte> stored, Span<byte> payload)
    {
        var codec = Codec();
        if (codec == 0)
            return false;
        lock (CodecGate)
            return DirectStorageApi.Decompress(codec, stored, payload, out var written) >= 0 && written == payload.Length;
    }

    private static nint Codec()
    {
        lock (CodecGate)
        {
            if (!_codecTried)
            {
                _codecTried = true;
                _codec = DirectStorageApi.CreateCodec(DStorage.CompressionGDeflate, 0);
            }

            return _codec;
        }
    }

    // A read refreshes the write time: the prune below keeps what is used.
    private static void Touch(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Deletes the least recently used packs while the folder is over <see cref="Budget"/>.</summary>
    public static void Prune()
    {
        try
        {
            var files = new DirectoryInfo(Folder).GetFiles("*" + GpuPack.Extension);
            var total = files.Sum(f => f.Length);
            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (total <= Budget)
                    break;
                total -= file.Length;
                file.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
