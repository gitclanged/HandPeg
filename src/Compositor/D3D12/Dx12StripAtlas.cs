using System.Numerics;
using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor.Dx12;

/// <summary>
/// Pure geometry layout for a GPU strip atlas (<see cref="Dx12StripAtlas"/>): packs <see cref="TileCount"/> thumbnail
/// cells into a single 2D GPU texture (<see cref="Columns"/> x <see cref="Rows"/>) within D3D12's 16384 texture limit.
/// </summary>
public readonly record struct StripAtlasLayout(int TileCount, int Columns, int Rows, int CellWidth, int CellHeight)
{
    public int AtlasWidth => Columns * CellWidth;

    public int AtlasHeight => Rows * CellHeight;

    public int AtlasStride => AtlasWidth * 4;

    public long AtlasBytes => (long)AtlasStride * AtlasHeight;

    public int StripWidth => TileCount * CellWidth;

    public int StripStride => StripWidth * 4;

    public long StripBytes => (long)StripStride * CellHeight;

    /// <summary>Pixel rectangle of tile <paramref name="tileIndex"/> inside the GPU atlas.</summary>
    public (int X, int Y, int Width, int Height) RectOf(int tileIndex)
    {
        if (tileIndex < 0 || tileIndex >= TileCount)
            throw new ArgumentOutOfRangeException(nameof(tileIndex));
        return ((tileIndex % Columns) * CellWidth, (tileIndex / Columns) * CellHeight, CellWidth, CellHeight);
    }

    /// <summary>
    /// Computes a strip atlas layout for a horizontal filmstrip: stays 1 row when <c>tileCount * cellWidth</c> fits in
    /// <paramref name="maxAtlasWidth"/>, otherwise wraps into minimal rows so the GPU texture stays valid.
    /// </summary>
    public static StripAtlasLayout ForFilmstrip(int tileCount, int cellWidth, int cellHeight, int maxAtlasWidth = D3D12.MaxTexture2D)
    {
        tileCount = Math.Max(tileCount, 1);
        cellWidth = Math.Clamp(cellWidth, 1, maxAtlasWidth);
        cellHeight = Math.Clamp(cellHeight, 1, D3D12.MaxTexture2D);
        var maxCols = Math.Max(maxAtlasWidth / cellWidth, 1);
        var cols = Math.Min(tileCount, maxCols);
        var rows = (tileCount + cols - 1) / cols;
        if (rows * cellHeight > D3D12.MaxTexture2D)
            throw new ArgumentOutOfRangeException(nameof(tileCount), "Strip atlas exceeds D3D12 max texture height.");
        return new StripAtlasLayout(tileCount, cols, rows, cellWidth, cellHeight);
    }

    /// <summary>Computes a 2D sprite-sheet atlas layout (matching <c>GpuProgramStrip</c>'s fixed-column sheets).</summary>
    public static StripAtlasLayout ForGrid(int tileCount, int columns, int cellWidth, int cellHeight)
    {
        tileCount = Math.Max(tileCount, 1);
        columns = Math.Max(columns, 1);
        cellWidth = Math.Clamp(cellWidth, 1, D3D12.MaxTexture2D);
        cellHeight = Math.Clamp(cellHeight, 1, D3D12.MaxTexture2D);
        var rows = (tileCount + columns - 1) / columns;
        if (columns * cellWidth > D3D12.MaxTexture2D || rows * cellHeight > D3D12.MaxTexture2D)
            throw new ArgumentOutOfRangeException(nameof(tileCount), "Grid strip atlas exceeds D3D12 max texture dimension.");
        return new StripAtlasLayout(tileCount, columns, rows, cellWidth, cellHeight);
    }

    /// <summary>Repacks a multi-row GPU atlas into a 1D horizontal filmstrip (<see cref="StripWidth"/> x <see cref="CellHeight"/>).</summary>
    public static void UnpackToHorizontalStrip(in StripAtlasLayout layout, ReadOnlySpan<byte> atlasBytes, Span<byte> horizontalStripBytes)
    {
        if (atlasBytes.Length < layout.AtlasBytes)
            throw new ArgumentException("Atlas buffer is smaller than layout.AtlasBytes.", nameof(atlasBytes));
        if (horizontalStripBytes.Length < layout.StripBytes)
            throw new ArgumentException("Strip buffer is smaller than layout.StripBytes.", nameof(horizontalStripBytes));

        if (layout.Rows == 1 && layout.Columns == layout.TileCount)
        {
            atlasBytes[..(int)layout.AtlasBytes].CopyTo(horizontalStripBytes);
            return;
        }

        var cellRowBytes = layout.CellWidth * 4;
        var atlasStride = layout.AtlasStride;
        var stripStride = layout.StripStride;
        for (var i = 0; i < layout.TileCount; i++)
        {
            var (sx, sy, _, _) = layout.RectOf(i);
            var dstXBytes = i * cellRowBytes;
            for (var y = 0; y < layout.CellHeight; y++)
            {
                atlasBytes.Slice((sy + y) * atlasStride + sx * 4, cellRowBytes)
                    .CopyTo(horizontalStripBytes.Slice(y * stripStride + dstXBytes, cellRowBytes));
            }
        }
    }

    /// <summary>Extracts a single tile's tight 4-Bpp pixels from an atlas readback buffer.</summary>
    public static void ExtractTile(in StripAtlasLayout layout, ReadOnlySpan<byte> atlasBytes, int tileIndex, Span<byte> tileBytes)
    {
        var (sx, sy, w, h) = layout.RectOf(tileIndex);
        var rowBytes = w * 4;
        if (tileBytes.Length < (long)rowBytes * h)
            throw new ArgumentException("Tile buffer is too small.", nameof(tileBytes));

        var atlasStride = layout.AtlasStride;
        for (var y = 0; y < h; y++)
            atlasBytes.Slice((sy + y) * atlasStride + sx * 4, rowBytes).CopyTo(tileBytes.Slice(y * rowBytes, rowBytes));
    }
}

/// <summary>
/// GPU strip-atlas single-readback helper (Pass 6.1.1 DX12 Turbo): stamps N thumbnail frames into one GPU atlas
/// texture via <c>CSStripAtlasBlit</c> (GPU box-downsample + BGRA pack) or exact <c>CopyTextureRegion</c>, then reads
/// back the entire strip in ONE GPU-&gt;CPU sync instead of N separate per-frame readback stalls.
/// </summary>
internal sealed unsafe class Dx12StripAtlas : IDisposable
{
    public const string BlitEntry = "CSStripAtlasBlit";

    private readonly Dx12Device _gpu;
    private readonly bool _computeCapable;
    private Dx12Texture? _atlas;
    private nint _readback;
    private ulong _readbackCapacity;
    private bool _disposed;

    public Dx12StripAtlas(Dx12Device gpu, in StripAtlasLayout layout, bool useComputeDownsample = true)
    {
        _gpu = gpu ?? throw new ArgumentNullException(nameof(gpu));
        Layout = layout;
        _computeCapable = useComputeDownsample && gpu.Capabilities.Bindless;

        // R8G8B8A8_UNORM is guaranteed typed UAV on every D3D12 device + WARP (CSStripAtlasBlit swizzles .bgra for Bgr32).
        var format = _computeCapable ? Dxgi12Format.R8G8B8A8Unorm : Dxgi12Format.B8G8R8A8Unorm;
        var flags = _computeCapable
            ? D3D12.ResourceFlagAllowRenderTarget | D3D12.ResourceFlagAllowUnorderedAccess
            : D3D12.ResourceFlagAllowRenderTarget;
        _atlas = Dx12Texture.Create(gpu, layout.AtlasWidth, layout.AtlasHeight, format, flags, Dx12Usage.Common, "HandPeg strip atlas");
    }

    public StripAtlasLayout Layout { get; }

    public Dx12Texture Atlas => _atlas ?? throw new ObjectDisposedException(nameof(Dx12StripAtlas));

    /// <summary>Total tile stamps recorded into this atlas.</summary>
    public int TilesStamped { get; private set; }

    /// <summary>Number of GPU-&gt;CPU readbacks executed (1 per full strip instead of N).</summary>
    public int ReadbackCount { get; private set; }

    /// <summary>Total bytes copied out through single-readback calls.</summary>
    public long TotalBytesReadBack { get; private set; }

    /// <summary>
    /// Stamps a source SRV into slot <paramref name="tileIndex"/> using <c>CSStripAtlasBlit</c> on the GPU (optional
    /// integer box-filter downsample + BGRA swizzle + opaque alpha). Records onto <paramref name="list"/> without
    /// submitting or stalling.
    /// </summary>
    public void StampTile(
        Dx12CommandList list,
        int tileIndex,
        uint sourceSrv,
        int sourceWidth,
        int sourceHeight,
        int boxFactor = 0,
        bool outputBgra = true,
        bool opaqueAlpha = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_computeCapable)
            throw new InvalidOperationException("This strip atlas was created without compute support; use StampTileExact.");

        var atlas = Atlas;
        var (dstX, dstY, dstW, dstH) = Layout.RectOf(tileIndex);
        var factor = boxFactor > 0
            ? boxFactor
            : sourceWidth >= dstW && sourceHeight >= dstH && sourceWidth % dstW == 0 && sourceHeight % dstH == 0 && sourceWidth / dstW == sourceHeight / dstH
                ? sourceWidth / dstW
                : 1;

        atlas.Use(list, Dx12Usage.ComputeUnorderedAccess);

        var indices = stackalloc uint[(int)Dx12RootSignatures.DrawIndexCount];
        indices[0] = sourceSrv;
        indices[1] = atlas.Uav;
        indices[2] = 0;
        indices[3] = 0;
        indices[4] = (uint)dstW;
        indices[5] = (uint)dstH;
        indices[6] = (outputBgra ? 1u : 0u) | (opaqueAlpha ? 2u : 0u);
        indices[7] = 0;
        *(Vector4*)(indices + 8) = new Vector4(factor, 0, 0, 0);
        indices[12] = (uint)dstX;
        indices[13] = (uint)dstY;
        indices[14] = (uint)Math.Max(sourceWidth, 1);
        indices[15] = (uint)Math.Max(sourceHeight, 1);

        var state = _gpu.Pipelines.Standard(BlitEntry);
        list.List.SetComputeRootSignature(_gpu.Pipelines.RootSignature);
        list.List.SetPipelineState(state);
        list.List.SetComputeRoot32BitConstants(Dx12RootSignatures.DrawIndices, Dx12RootSignatures.DrawIndexCount, indices, 0);
        list.Dispatch((uint)(dstW + 7) / 8, (uint)(dstH + 7) / 8);

        TilesStamped++;
    }

    /// <summary>Stamps an already-sized <see cref="Dx12Texture"/> directly into slot <paramref name="tileIndex"/> via GPU CopyTextureRegion.</summary>
    public void StampTileExact(Dx12CommandList list, int tileIndex, Dx12Texture source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var atlas = Atlas;
        var (dstX, dstY, dstW, dstH) = Layout.RectOf(tileIndex);
        if (source.Width < dstW || source.Height < dstH)
            throw new ArgumentException($"Source texture ({source.Width}x{source.Height}) is smaller than atlas cell ({dstW}x{dstH}).", nameof(source));

        source.Use(list, Dx12Usage.CopySource);
        atlas.Use(list, Dx12Usage.CopyDest);
        list.FlushBarriers();

        var srcLoc = new TextureCopyLocation { Resource = source.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = 0 };
        var dstLoc = new TextureCopyLocation { Resource = atlas.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = 0 };
        var box = new Box { Left = 0, Top = 0, Front = 0, Right = (uint)dstW, Bottom = (uint)dstH, Back = 1 };
        list.List.CopyTextureRegion(&dstLoc, (uint)dstX, (uint)dstY, 0, &srcLoc, &box);

        TilesStamped++;
    }

    /// <summary>
    /// Executes ONE GPU-&gt;CPU readback for the entire atlas (all stamped tiles in one submission and fence wait),
    /// copying tight 4-Bpp rows into <paramref name="destinationAtlasBytes"/>.
    /// </summary>
    public void ReadBackSingle(Dx12CommandList list, Span<byte> destinationAtlasBytes, int timeoutMilliseconds = 10_000)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (destinationAtlasBytes.Length < Layout.AtlasBytes)
            throw new ArgumentException($"Destination span ({destinationAtlasBytes.Length} B) is smaller than atlas ({Layout.AtlasBytes} B).", nameof(destinationAtlasBytes));

        var atlas = Atlas;
        var (footprint, totalBytes) = atlas.Footprint();
        EnsureReadbackBuffer(totalBytes);

        atlas.Use(list, Dx12Usage.CopySource);
        atlas.CopyTo(list, _readback);
        atlas.Use(list, Dx12Usage.Common);

        var fenceValue = list.Submit();
        if (!list.Queue.Fence.Wait(fenceValue, timeoutMilliseconds))
            Dx12Queue.TimedOut(_gpu, "Waiting for strip-atlas single readback");

        GpuFrame.CopyOut(_readback, footprint, destinationAtlasBytes, Layout.AtlasStride, Layout.AtlasStride, Layout.AtlasHeight);
        ReadbackCount++;
        TotalBytesReadBack += Layout.AtlasBytes;
    }

    /// <summary>Reads back the atlas in ONE GPU sync and unpacks it directly into a 1D horizontal filmstrip buffer.</summary>
    public void ReadBackAsHorizontalStrip(Dx12CommandList list, Span<byte> horizontalStripBytes, int timeoutMilliseconds = 10_000)
    {
        if (Layout.Rows == 1 && Layout.Columns == Layout.TileCount)
        {
            ReadBackSingle(list, horizontalStripBytes, timeoutMilliseconds);
            return;
        }

        var atlasBytes = new byte[Layout.AtlasBytes];
        ReadBackSingle(list, atlasBytes, timeoutMilliseconds);
        StripAtlasLayout.UnpackToHorizontalStrip(Layout, atlasBytes, horizontalStripBytes);
    }

    private void EnsureReadbackBuffer(ulong requiredBytes)
    {
        var bytes = Math.Max(requiredBytes, 256UL);
        if (_readback != 0 && _readbackCapacity >= bytes)
            return;

        Com.Release(ref _readback);
        var heap = D3D12.Heap(D3D12.HeapTypeReadback);
        var desc = D3D12.Buffer(bytes);
        Com.Check(_gpu.Device.CreateCommittedResource(heap, D3D12.HeapFlagNone, desc, D3D12.StateCopyDest, null, out _readback),
            "CreateCommittedResource (strip atlas readback)");
        D3D12.Name(_readback, "HandPeg strip atlas readback");
        _readbackCapacity = bytes;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Com.Release(ref _readback);
        _readbackCapacity = 0;
        _atlas?.Dispose();
        _atlas = null;
    }
}
