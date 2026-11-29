using System.IO;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.Cache;

/// <summary>
/// Pixel layout of a cached render frame tile (<see cref="SmartRenderCache"/>).
/// All layouts are stored in D3D12 copyable-footprint alignment so <see cref="Storage.Dx12Streamer"/> can stream
/// them straight from NVMe into VRAM with a single DirectStorage request.
/// </summary>
public enum RenderCacheTileFormat : byte
{
    /// <summary>BGRA8 (4 bytes/pixel, sRGB display or SDR composite output).</summary>
    Bgra8 = 0,

    /// <summary>RGBA16F (8 bytes/pixel, linear-light HDR compositor canvas).</summary>
    Rgba16F = 1,

    /// <summary>NV12 4:2:0 8-bit planar (direct zero-conversion reuse by <see cref="GpuExport"/>).</summary>
    Nv12 = 2,

    /// <summary>P010 4:2:0 10-bit planar (direct zero-conversion HDR reuse by <see cref="GpuExport"/>).</summary>
    P010 = 3,
}

/// <summary>
/// Configuration for the DirectStorage GPU GDeflate Smart Render Cache (<see cref="SmartRenderCache"/> and
/// <see cref="SmartRenderCacheBaker"/>). Immutable snapshot; apply updates via <see cref="SmartRenderCache.Configure"/>.
/// </summary>
public sealed record RenderCacheSettings
{
    /// <summary>Default disk budget (8 GB) and user-facing clamp bounds (64 MB to 256 GB).</summary>
    public const long DefaultDiskBudgetBytes = 8L << 30;
    public const long MinUserDiskBudgetBytes = 64L << 20;
    public const long MaxUserDiskBudgetBytes = 256L << 30;

    /// <summary>Absolute lower floor accepted for programmatic/test budgets (16 KB).</summary>
    public const long MinDiskBudgetBytes = 16L << 10;

    /// <summary>Default idle settle delay (ms) after playback, scrubbing, or editing stops before baking resumes.</summary>
    public const int DefaultIdleSettleMs = 500;

    /// <summary>Minimum compression ratio (stored / payload) required to keep GDeflate output over raw bytes.</summary>
    public const double DefaultCompressionThreshold = 0.92;

    /// <summary>Master enable switch for smart render caching and background idle baking.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Custom cache directory on NVMe/local storage; null or whitespace defaults to <c>%DataRoot%\cache\render-cache</c>.
    /// </summary>
    public string? CacheDirectory { get; init; }

    /// <summary>Maximum on-disk bytes kept in <see cref="CacheDirectory"/> before LRU eviction runs.</summary>
    public long DiskBudgetBytes { get; init; } = DefaultDiskBudgetBytes;

    /// <summary>
    /// Compress tiles with DirectStorage GDeflate so NVMe reads decompress directly on the GPU (zero CPU decompression).
    /// Respects <c>HANDPEG_RENDER_CACHE_COMPRESS=0</c>.
    /// </summary>
    public bool UseGDeflate { get; init; } = Environment.GetEnvironmentVariable("HANDPEG_RENDER_CACHE_COMPRESS") != "0";

    /// <summary>
    /// DirectStorage compression level (<see cref="DStorage.CompressFastest"/> = -1 by default for low CPU impact on
    /// background baking; 0 = default, 1 = best ratio).
    /// </summary>
    public int CompressionLevel { get; init; } = DStorage.CompressFastest;

    /// <summary>Keep GDeflate payload only when <c>stored &lt; payload * CompressionRatioThreshold</c>.</summary>
    public double CompressionRatioThreshold { get; init; } = DefaultCompressionThreshold;

    /// <summary>Milliseconds of uninterrupted idle required before the background baker starts or resumes work.</summary>
    public int IdleSettleMs { get; init; } = DefaultIdleSettleMs;

    /// <summary>Default tile format baked for timeline playback/export reuse.</summary>
    public RenderCacheTileFormat PreferredFormat { get; init; } = RenderCacheTileFormat.Bgra8;

    /// <summary>Require an NVMe/SCM volume for DirectStorage GPU GDeflate streaming (non-NVMe uses CopyQueue fallback).</summary>
    public bool RequireNvmeForDirectStorage { get; init; } = true;

    /// <summary>Resolves the effective cache folder path without creating it on disk.</summary>
    public string ResolveDirectory()
    {
        if (!string.IsNullOrWhiteSpace(CacheDirectory))
        {
            var trimmed = CacheDirectory.Trim().Trim('"');
            if (trimmed.Length > 0)
                return Path.GetFullPath(trimmed);
        }

        return Path.Combine(AppPaths.Cache, "render-cache");
    }

    /// <summary>Returns a validated copy with clamped compression level, threshold, budget, and settle delay.</summary>
    /// <param name="clampToUserBounds">True for UI/settings persistence; false permits small budgets for unit tests.</param>
    public RenderCacheSettings Validate(bool clampToUserBounds = false)
    {
        var minBudget = clampToUserBounds ? MinUserDiskBudgetBytes : MinDiskBudgetBytes;
        var budget = Math.Clamp(DiskBudgetBytes, minBudget, MaxUserDiskBudgetBytes);
        var level = Math.Clamp(CompressionLevel, DStorage.CompressFastest, DStorage.CompressBestRatio);
        var threshold = double.IsFinite(CompressionRatioThreshold) ? Math.Clamp(CompressionRatioThreshold, 0.5, 0.99) : DefaultCompressionThreshold;
        var settle = Math.Clamp(IdleSettleMs, 0, 30_000);
        return this with
        {
            DiskBudgetBytes = budget,
            CompressionLevel = level,
            CompressionRatioThreshold = threshold,
            IdleSettleMs = settle,
        };
    }

    /// <summary>Returns the DXGI format constant (<see cref="Dxgi12Format"/>) for <paramref name="format"/>.</summary>
    public static uint DxgiFormatOf(RenderCacheTileFormat format) => format switch
    {
        RenderCacheTileFormat.Rgba16F => Dxgi12Format.R16G16B16A16Float,
        RenderCacheTileFormat.Nv12 => Dxgi12Format.Nv12,
        RenderCacheTileFormat.P010 => Dxgi12Format.P010,
        _ => Dxgi12Format.B8G8R8A8Unorm,
    };

    /// <summary>Bytes per pixel for single-plane formats, or luma sample size (1/2) for NV12/P010.</summary>
    public static int BytesPerSampleOf(RenderCacheTileFormat format) => format switch
    {
        RenderCacheTileFormat.Rgba16F => 8,
        RenderCacheTileFormat.Nv12 => 1,
        RenderCacheTileFormat.P010 => 2,
        _ => 4,
    };

    /// <summary>True when <paramref name="format"/> is a 2-plane YUV 4:2:0 layout (NV12 or P010).</summary>
    public static bool IsPlanar(RenderCacheTileFormat format) => format is RenderCacheTileFormat.Nv12 or RenderCacheTileFormat.P010;
}
