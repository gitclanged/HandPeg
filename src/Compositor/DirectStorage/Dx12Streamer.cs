using System.IO;
using HandPegApp.Compositor.Cache;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.Storage;

/// <summary>How the worker's streamer moves packs into VRAM.</summary>
internal enum StreamPath
{
    /// <summary>Not started yet (the first composite has not happened): requests are declined and the caller uploads from the section.</summary>
    Pending,

    /// <summary>DirectStorage: one request per pack, NVMe to VRAM, GDeflate decompressed on the GPU where the device offers it.</summary>
    DirectStorage,

    /// <summary>The fallback: the pack read (and GDeflate decompressed) by a pool thread into a GPU_UPLOAD (ReBAR) or UPLOAD buffer, then copied on the copy queue.</summary>
    CopyQueue,
}

/// <summary>Where a streamed texture is.</summary>
internal enum StreamState
{
    Pending,
    Ready,
    Failed,

    /// <summary>Its slot was invalidated or re-requested while it streamed: released, never drawn.</summary>
    Stale,
}

/// <summary>
/// A resource-table texture streamed from a pack: a 2D texture (mask, still, curve) or a 3D LUT, in COMMON (enhanced: LayoutCommon) once
/// <see cref="State"/> is Ready. The consumer makes its queue wait on <see cref="Fence"/> (<see cref="WaitOn"/>, a GPU wait, no CPU block)
/// before the first read, then owns it (Dispose).
/// </summary>
internal sealed unsafe class StreamedTexture : IDisposable
{
    private readonly Dx12Device _gpu;
    private nint _volume;
    private int _state;

    internal StreamedTexture(Dx12Device gpu, int slot, int generation, in GpuPackHeader header)
    {
        _gpu = gpu;
        (Slot, Generation, Header) = (slot, generation, header);
    }

    public int Slot { get; }

    /// <summary>The client's resource generation the texture was requested for (CompositorClient.SetResource's per-id counter).</summary>
    public int Generation { get; }

    public GpuPackHeader Header { get; }

    /// <summary>The 2D texture (masks, stills, curves); null for a LUT.</summary>
    public Dx12Texture? Texture { get; internal set; }

    public nint Resource => Texture?.Resource ?? _volume;

    /// <summary>The persistent SRV (bindless heap index) of the texture or volume.</summary>
    public uint Srv { get; private set; } = uint.MaxValue;

    public StreamState State => (StreamState)Volatile.Read(ref _state);

    internal void SetState(StreamState state) => Volatile.Write(ref _state, (int)state);

    /// <summary>The path that streamed it.</summary>
    public StreamPath Path { get; internal set; }

    /// <summary>The fence and value that mark the data written (DirectStorage's own fence, or the copy queue's).</summary>
    public Dx12Fence? Fence { get; internal set; }

    public ulong FenceValue { get; internal set; }

    // DirectStorage: the open file and the status-array entry; copy queue: the staging lease (Pass 6.0B3: pooled GPU_UPLOAD) and its pool.
    internal nint File;
    internal uint StatusIndex = uint.MaxValue;
    internal Dx12StagingPool.Lease? Staging;
    internal Dx12StagingPool? StagingPool;

    /// <summary>Makes <paramref name="queue"/> wait (on the GPU) until the data is written.</summary>
    public void WaitOn(Dx12Queue queue)
    {
        if (Fence is { } fence && FenceValue != 0)
            queue.GpuWait(fence, FenceValue);
    }

    internal void MakeDestination()
    {
        var header = Header;
        if (!header.IsVolume)
        {
            Texture = Dx12Texture.Create(_gpu, header.Width, header.Height, header.Format, D3D12.ResourceFlagNone, Dx12Usage.Common,
                "HandPeg streamed " + header.Kind);
            Srv = Texture.Srv;
            return;
        }

        var desc = VolumeDesc(header);
        var heap = D3D12.Heap(D3D12.HeapTypeDefault);
        _gpu.CountTexture();
        var hr = _gpu.Capabilities.EnhancedBarriers
            ? new D3D12DeviceRef(_gpu.Device10Pointer).CreateCommittedResource3(heap, D3D12.HeapFlagNone, ResourceDesc1.From(desc), D3D12.LayoutCommon, null, out _volume)
            : _gpu.Device.CreateCommittedResource(heap, D3D12.HeapFlagNone, desc, D3D12.StateCommon, null, out _volume);
        Com.Check(hr, "CreateCommittedResource (streamed LUT)");
        D3D12.Name(_volume, "HandPeg streamed Lut3D");
        Srv = _gpu.Descriptors.AllocatePersistent();
        var view = new ShaderResourceViewDesc12
        {
            Format = header.Format,
            ViewDimension = D3D12.SrvDimensionTexture3D,
            Shader4ComponentMapping = D3D12.DefaultComponentMapping,
            Texture2DMostDetailedMip = 0,
            Texture2DMipLevels = 1,
        };
        _gpu.Device.CreateShaderResourceView(_volume, &view, _gpu.Descriptors.Cpu(Srv));
    }

    internal static ResourceDesc VolumeDesc(in GpuPackHeader header) => new()
    {
        Dimension = D3D12.DimensionTexture3D,
        Width = (ulong)header.Width,
        Height = (uint)header.Height,
        DepthOrArraySize = (ushort)header.Depth,
        MipLevels = 1,
        Format = header.Format,
        SampleCount = 1,
        Layout = D3D12.LayoutUnknown,
        Flags = D3D12.ResourceFlagNone,
    };

    internal ResourceDesc Desc => Header.IsVolume ? VolumeDesc(Header) : Texture?.Desc ?? default;

    /// <summary>Closes the file and gives the staging lease back (reused once the copy that read it passes: the data is written, or never will be).</summary>
    internal void ReleaseTransfer()
    {
        if (File != 0)
        {
            DirectStorageApi.CloseFile(File);
            Com.Release(ref File);
        }

        StagingPool?.Return(Staging, Fence, FenceValue);
        (Staging, StagingPool) = (null, null);
    }

    public void Dispose()
    {
        ReleaseTransfer();
        Texture?.Dispose();
        Texture = null;
        if (_volume != 0)
        {
            if (Srv != uint.MaxValue)
                _gpu.Descriptors.FreePersistent(Srv);
            Com.Release(ref _volume);
        }

        Srv = uint.MaxValue;
    }
}

/// <summary>
/// A Smart Render Cache frame tile (<see cref="SmartRenderCache"/>, <c>.hprc</c>) streamed straight from NVMe into a
/// VRAM <see cref="Dx12Texture"/> (in <see cref="Dx12Usage.Common"/>) with zero CPU decompression on DirectStorage
/// GPU GDeflate queues (or via pooled staging on the copy-queue fallback).
/// </summary>
internal sealed unsafe class StreamedRenderTile : IDisposable
{
    private readonly Dx12Device _gpu;
    private int _state;

    internal StreamedRenderTile(Dx12Device gpu, string filePath, in RenderCacheTileHeader header, ulong groupTag, long generation, SmartRenderCache? ownerCache)
    {
        _gpu = gpu;
        (FilePath, Header, GroupTag, Generation, OwnerCache) = (filePath, header, groupTag, generation, ownerCache);
    }

    public string FilePath { get; }

    public RenderCacheTileHeader Header { get; }

    public long ContentHash => Header.ContentHash;

    public ulong GroupTag { get; }

    public long Generation { get; }

    internal SmartRenderCache? OwnerCache { get; }

    public Dx12Texture? Texture { get; internal set; }

    public nint Resource => Texture?.Resource ?? 0;

    public uint Srv => Texture?.Srv ?? uint.MaxValue;

    public uint ChromaSrv => Texture?.ChromaSrv ?? uint.MaxValue;

    public StreamState State => (StreamState)Volatile.Read(ref _state);

    internal void SetState(StreamState state) => Volatile.Write(ref _state, (int)state);

    public StreamPath Path { get; internal set; }

    public Dx12Fence? Fence { get; internal set; }

    public ulong FenceValue { get; internal set; }

    internal nint File;
    internal uint StatusIndex = uint.MaxValue;
    internal Dx12StagingPool.Lease? Staging;
    internal Dx12StagingPool? StagingPool;
    private int _abandoned;

    /// <summary>
    /// v6.1.0 audit: the consumer gave the tile up (seek / cancel / trim) while DirectStorage or the copy queue may still write it
    /// (<see cref="Dx12Streamer.AbandonRenderTile"/>): the streamer alone releases it, once its transfer fence passes.
    /// </summary>
    public bool Abandoned => Volatile.Read(ref _abandoned) != 0;

    internal void MarkAbandoned() => Volatile.Write(ref _abandoned, 1);

    /// <summary>Makes <paramref name="queue"/> wait on the GPU until the tile has landed in VRAM.</summary>
    public void WaitOn(Dx12Queue queue)
    {
        if (Fence is { } fence && FenceValue != 0)
            queue.GpuWait(fence, FenceValue);
    }

    internal void MakeDestination()
    {
        Texture = Dx12Texture.Create(_gpu, Header.Width, Header.Height, Header.DxgiFormat, D3D12.ResourceFlagNone, Dx12Usage.Common,
            "HandPeg render-cache tile");
    }

    internal void ReleaseTransfer()
    {
        if (File != 0)
        {
            DirectStorageApi.CloseFile(File);
            Com.Release(ref File);
        }

        StagingPool?.Return(Staging, Fence, FenceValue);
        (Staging, StagingPool) = (null, null);
    }

    public void Dispose()
    {
        ReleaseTransfer();
        Texture?.Dispose();
        Texture = null;
    }
}

/// <summary>
/// Streams GPU packs (<see cref="GpuPack"/>) into VRAM in the compositor worker: DirectStorage from an NVMe volume (GPU GDeflate where the
/// device offers it, near-zero CPU: one request, one fence signal), else the copy queue from a ReBAR/UPLOAD staging buffer. Started on a
/// pool thread after the first composite (<see cref="StartAfterFirstFrame"/>; dstorage.dll is never loaded before Frame 1), until when
/// requests are declined and the caller uploads from the shared section as before.
/// <para>Generation-safe: each request names the resource slot and the client's generation for it; <see cref="Invalidate"/> (the entry
/// changed or was cleared) cancels the slot's DirectStorage requests and marks what is still in flight stale. A stale or failed texture is
/// released once its fence passes (DirectStorage may still be writing it), so no reassigned slot ever draws old pixels.</para>
/// <para>Threading: <see cref="Request"/>, <see cref="Invalidate"/>, <see cref="Poll"/> and <see cref="Dispose"/> belong to the
/// worker's render thread; the copy path's file reads run on pool threads and submit under the streamer's lock.</para>
/// </summary>
internal sealed unsafe class Dx12Streamer : IDisposable
{
    /// <summary>The queue's capacity and status-array size: requests in flight beyond it are declined (the section path takes them).</summary>
    public const int Capacity = DStorage.MinQueueCapacity;

    /// <summary>The slot bits of a cancellation tag (slot in the high word, generation in the low).</summary>
    private const ulong SlotMask = 0xFFFF_FFFF_0000_0000;

    /// <summary>Bit 63 distinguishes render-cache tile cancellation tags from resource-table slot tags (0..63).</summary>
    private const ulong TileTagBit = 1UL << 63;
    private const ulong TileGroupMask = 0xFFFF_FFFF_0000_0000;

    private readonly Dx12Device _gpu;
    private readonly Lock _gate = new();
    private readonly int[] _current = new int[CompositorProtocol.MaxResources];
    private readonly List<StreamedTexture> _inFlight = [];
    private readonly List<StreamedRenderTile> _inFlightTiles = [];
    private readonly Dictionary<ulong, long> _tileGenerations = [];
    private readonly List<Task> _copies = [];

    // Review A1-3: copies whose list closed but whose submission then failed (the copy queue's signal after ExecuteCommandLists), so they may
    // still run: their texture (the destination) and staging lease are kept until a later signal on the copy queue passes (the queue runs in
    // order, so that marks the copy done too; ulong.MaxValue: none made yet) or the device is removed (it runs nothing more).
    private readonly List<(StreamedTexture Texture, Dx12StagingPool.Lease Lease, ulong After)> _quarantine = [];
    private readonly List<(StreamedRenderTile Tile, Dx12StagingPool.Lease Lease, ulong After)> _tileQuarantine = [];
    private nint _factory, _queue, _status;
    private Dx12Fence? _fence;
    private Dx12CommandList? _copyList;
    private uint _statusNext;
    private uint _stagingBytes = DStorage.DefaultStagingBytes;
    private Task? _start;
    private int _path;
    private volatile bool _disposed;

    public Dx12Streamer(Dx12Device gpu)
    {
        _gpu = gpu;
        Array.Fill(_current, int.MinValue);
    }

    public StreamPath Path => (StreamPath)Volatile.Read(ref _path);

    /// <summary>True when the DirectStorage queue decompresses GDeflate on the GPU (ControlBlock flag DirectStorageGpuDecompression).</summary>
    public bool GpuDecompression { get; private set; }

    /// <summary>Why the copy-queue path was taken (empty on DirectStorage).</summary>
    public string Reason { get; private set; } = "";

    /// <summary>Textures streamed by each path, and requests declined or failed (the section path took them).</summary>
    public int StreamedDirect => Volatile.Read(ref _streamedDirect);

    public int StreamedCopy => Volatile.Read(ref _streamedCopy);

    public int Declined => Volatile.Read(ref _declined);

    public int RenderTilesStreamedDirect => Volatile.Read(ref _tilesDirect);

    public int RenderTilesStreamedCopy => Volatile.Read(ref _tilesCopy);

    public int RenderTilesDeclined => Volatile.Read(ref _tilesDeclined);

    private int _streamedDirect, _streamedCopy, _declined;
    private int _tilesDirect, _tilesCopy, _tilesDeclined;
    private long _tilesAbandoned;

    /// <summary>Starts the streamer on a pool thread (idempotent; the worker calls it after its first composite).</summary>
    public Task StartAfterFirstFrame()
    {
        lock (_gate)
            return _start ??= Task.Run(Start);
    }

    private void Start()
    {
        var path = StreamPath.CopyQueue;
        try
        {
            _copyList = Dx12CommandList.Create(_gpu, _gpu.Copy, "Streaming copy");
            path = TryDirectStorage() ? StreamPath.DirectStorage : StreamPath.CopyQueue;
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            AppLog.Write("DirectStorage streaming falls back to the copy queue", ex);
            Reason = ex.Message;
        }

        GpuNativeBreadcrumbs.Mark("DirectStorage", path == StreamPath.DirectStorage
            ? (GpuDecompression ? "GPU GDeflate" : "CPU GDeflate") + ", staging " + (_stagingBytes >> 20).ToString(System.Globalization.CultureInfo.InvariantCulture) + " MB"
            : "copy queue: " + Reason);
        Volatile.Write(ref _path, (int)path);
    }

    private bool TryDirectStorage()
    {
        var setting = Environment.GetEnvironmentVariable("HANDPEG_DIRECTSTORAGE");
        if (setting == "0")
            return Fail("off (HANDPEG_DIRECTSTORAGE=0)");
        if (_gpu.IsWarp)
            return Fail("WARP device");
        if (!DirectStorageApi.LayoutHolds())
            return Fail("request layout mismatch");
        if (setting != "1" && !StorageBus.IsNvme(GpuPackStore.Folder))
            return Fail("pack folder on " + StorageBus.Describe(GpuPackStore.Folder) + ", not NVMe");

        _factory = DirectStorageApi.GetFactory(out var hr);
        if (_factory == 0)
            return Fail(DirectStorageApi.Problem.Length > 0 ? DirectStorageApi.Problem : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"DStorageGetFactory 0x{hr:X8}"));

        // A larger staging buffer on big cards: one request carries a whole 4K still (33 MB) without being split.
        _stagingBytes = _gpu.DedicatedVideoMemory >= 6L << 30 ? 64u << 20 : DStorage.DefaultStagingBytes;
        if (DirectStorageApi.SetStagingBufferSize(_factory, _stagingBytes) < 0)
            _stagingBytes = DStorage.DefaultStagingBytes;

        var desc = new DStorageQueueDesc { SourceType = DStorage.SourceFile, Capacity = Capacity, Priority = DStorage.PriorityNormal, Device = _gpu.DevicePointer };
        hr = DirectStorageApi.CreateQueue(_factory, desc, out _queue);
        if (hr < 0)
            return Fail(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"CreateQueue 0x{hr:X8}"));
        hr = DirectStorageApi.CreateStatusArray(_factory, Capacity, out _status);
        if (hr < 0)
            return Fail(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"CreateStatusArray 0x{hr:X8}"));

        var support = DirectStorageApi.CompressionSupport(_queue, DStorage.CompressionGDeflate);
        GpuDecompression = (support & (DStorage.SupportGpuOptimized | DStorage.SupportGpuFallback)) != 0;
        _fence = Dx12Fence.Create(_gpu.Device);
        D3D12.Name(_fence.Pointer, "HandPeg DirectStorage fence");
        return true;
    }

    private bool Fail(string why)
    {
        Reason = why;
        if (_queue != 0)
            DirectStorageApi.Close(_queue);
        Com.Release(ref _status);
        Com.Release(ref _queue);
        Com.Release(ref _factory);
        return false;
    }

    /// <summary>
    /// Starts streaming the pack of <paramref name="contentHash"/> into a new texture for resource <paramref name="slot"/> at the client's
    /// <paramref name="generation"/>; null (declined) when the streamer is not started, no matching pack is on disk, or the queue is full:
    /// the caller then uploads the section's pixels as before.
    /// </summary>
    public StreamedTexture? Request(int slot, int generation, long contentHash, GpuResourceKind kind, int width, int height, int depth)
    {
        if (_disposed || slot is < 0 or >= CompositorProtocol.MaxResources || contentHash == 0)
            return null;
        _current[slot] = generation;
        if (Path == StreamPath.Pending)
        {
            _ = StartAfterFirstFrame();
            return Decline();
        }

        if (!GpuPackStore.Has(contentHash, kind, width, height, depth, out var header))
            return Decline();

        lock (_gate)
        {
            if (_inFlight.Count >= Capacity)
                return Decline();
        }

        var texture = new StreamedTexture(_gpu, slot, generation, header);
        try
        {
            texture.MakeDestination();
            if (!FootprintMatches(texture))
            {
                texture.Dispose();
                return Decline();
            }

            var direct = Path == StreamPath.DirectStorage && header.StoredBytes <= _stagingBytes && header.PayloadBytes <= _stagingBytes;
            if (direct ? !EnqueueDirect(texture) : !EnqueueCopy(texture))
            {
                texture.Dispose();
                return Decline();
            }

            return texture;
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            texture.Dispose();
            return Decline();
        }
    }

    private StreamedTexture? Decline()
    {
        Interlocked.Increment(ref _declined);
        return null;
    }

    // The pack's payload must be exactly the device's copyable footprint of the texture (row pitch and total), or no request can take it.
    private bool FootprintMatches(StreamedTexture texture)
    {
        var desc = texture.Desc;
        PlacedSubresourceFootprint footprint;
        ulong total;
        _gpu.Device.GetCopyableFootprints(desc, 0, 1, 0, &footprint, null, null, &total);
        return footprint.RowPitch == texture.Header.RowPitch && total == texture.Header.PayloadBytes;
    }

    private bool EnqueueDirect(StreamedTexture texture)
    {
        var header = texture.Header;
        if (DirectStorageApi.OpenFile(_factory, GpuPackStore.PathOf(header.ContentHash), out texture.File) < 0)
            return false;

        var request = new DStorageRequest
        {
            CompressionFormat = header.Compression,
            SourceAndDestination = DStorageRequest.Kinds(DStorage.SourceFile, DStorage.DestinationMultipleSubresources),
            SourceFile = texture.File,
            SourceOffset = GpuPack.HeaderBytes,
            SourceSize = header.StoredBytes,
            DestinationResource = texture.Resource,
            DestinationFirstSubresource = 0,
            UncompressedSize = header.PayloadBytes,
            CancellationTag = TagOf(texture.Slot, texture.Generation),
        };

        lock (_gate)
        {
            texture.StatusIndex = _statusNext++ % Capacity;
            texture.Fence = _fence;
            texture.FenceValue = _fence!.NextValue();
            texture.Path = StreamPath.DirectStorage;
            DirectStorageApi.EnqueueRequest(_queue, &request);
            DirectStorageApi.EnqueueStatus(_queue, _status, texture.StatusIndex);
            DirectStorageApi.EnqueueSignal(_queue, _fence.Pointer, texture.FenceValue);
            DirectStorageApi.Submit(_queue);
            _inFlight.Add(texture);
        }

        Interlocked.Increment(ref _streamedDirect);
        return true;
    }

    // The copy path: a pool thread reads and decompresses the pack into the staging buffer, then records and submits the copy.
    private bool EnqueueCopy(StreamedTexture texture)
    {
        if (_copyList is null)
            return false;
        texture.Path = StreamPath.CopyQueue;
        lock (_gate)
        {
            _inFlight.Add(texture);
            _copies.RemoveAll(static task => task.IsCompleted);
            _copies.Add(Task.Run(() => Copy(texture)));
        }

        Interlocked.Increment(ref _streamedCopy);
        return true;
    }

    // Any failure marks the texture Failed so Poll retires it: an exception outside the expected ones (a copy list left recording by a
    // failed submit, a damaged pack the codec rejects) would otherwise fault this pool task unobserved and leave the texture Pending in
    // _inFlight for good, holding one of the queue's Capacity places (Pass 6.0A3 L2).
    private void Copy(StreamedTexture texture)
    {
        try
        {
            if (!CopyFromPack(texture))
                texture.SetState(StreamState.Failed);
        }
        catch (Exception ex)
        {
            if (ex is not (IOException or UnauthorizedAccessException or OutOfMemoryException or GpuException))
                AppLog.Write("A streamed pack copy failed", ex);
            texture.SetState(StreamState.Failed);
        }
    }

    private bool CopyFromPack(StreamedTexture texture)
    {
        var header = texture.Header;
        if (_disposed || _current[texture.Slot] != texture.Generation)
            return false;

        var stored = new byte[header.StoredBytes];
        using (var file = new FileStream(GpuPackStore.PathOf(header.ContentHash), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.SequentialScan))
        {
            file.Position = GpuPack.HeaderBytes;
            if (file.ReadAtLeast(stored, stored.Length, throwOnEndOfStream: false) != stored.Length)
                return false;
        }

        // Pass 6.0B3: pooled ReBAR (GPU_UPLOAD) staging within the device's budget (else UPLOAD, silently), no buffer made per pack: the CPU
        // writes straight into VRAM and the copy never crosses PCIe again. A GDeflate payload is inflated in cached scratch first (inflating
        // reads back what it wrote: never from write-combined memory), then copied in one sequential burst.
        // Review F9: the lease is this task's until its copy is submitted; only then, under the teardown lock and with the copy's fence, does
        // it become the texture's. A copy Dispose stopped waiting for keeps writing its own lease (never one teardown gave back or freed) and
        // returns it unfenced when it gives up (the pool frees it once disposed).
        var lease = _gpu.Staging.Rent(header.PayloadBytes, "HandPeg streaming staging");
        var submitted = false;
        try
        {
            var payload = new Span<byte>(lease.Cpu, (int)header.PayloadBytes);
            if (header.Compression == DStorage.CompressionGDeflate)
            {
                var scratch = System.Buffers.ArrayPool<byte>.Shared.Rent((int)header.PayloadBytes);
                try
                {
                    var inflated = scratch.AsSpan(0, (int)header.PayloadBytes);
                    if (!GpuPackStore.Decompress(stored, inflated))
                        return false;
                    inflated.CopyTo(payload);
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(scratch);
                }
            }
            else
            {
                stored.AsSpan(0, (int)header.PayloadBytes).CopyTo(payload);
            }

            var source = new TextureCopyLocation
            {
                Resource = lease.Buffer,
                Type = TextureCopyLocation.TypePlacedFootprint,
                FootprintOffset = 0,
                FootprintFormat = header.Format,
                FootprintWidth = (uint)header.Width,
                FootprintHeight = (uint)header.Height,
                FootprintDepth = (uint)header.Depth,
                FootprintRowPitch = header.RowPitch,
            };
            var destination = new TextureCopyLocation { Resource = texture.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = 0 };
            lock (_gate)
            {
                if (_disposed)
                    return false;

                // Both in COMMON: the copy queue promotes the destination to COPY_DEST and it decays back once the list completes.
                _copyList!.Begin();
                _copyList.FlushBarriers();
                _copyList.List.CopyTextureRegion(&destination, 0, 0, 0, &source, null);
                ulong value;
                try
                {
                    value = _copyList.Submit();
                }
                catch (Exception) when (!_copyList.IsRecording)
                {
                    // Review A1-3: the list closed, so ExecuteCommandLists ran though the signal after it failed: the copy may still read the
                    // lease and write the destination, so both wait in quarantine (Poll releases them). A failure before the close ran nothing:
                    // the finally returns the lease.
                    _inFlight.Remove(texture);
                    _quarantine.Add((texture, lease, ulong.MaxValue));
                    submitted = true;
                    throw;
                }

                (texture.Staging, texture.StagingPool, texture.FenceValue, texture.Fence) = (lease, _gpu.Staging, value, _gpu.Copy.Fence);
                submitted = true;
            }

            return true;
        }
        finally
        {
            if (!submitted)
                _gpu.Staging.Return(lease, null, 0);
        }
    }

    private static ulong TagOf(int slot, int generation) => ((ulong)(uint)slot << 32) | (uint)generation;

    private static ulong TileTagOf(ulong groupTag, long generation) => TileTagBit | (((groupTag & 0x7FFF_FFFFUL) << 32) | (uint)generation);

    // ----- Smart Render Cache (Pass 6.1.1): zero-CPU DirectStorage GDeflate NVMe -> VRAM frame-tile streaming -----

    /// <summary>
    /// Streams a Smart Render Cache frame tile (<see cref="SmartRenderCache"/>, <c>.hprc</c>) straight from NVMe into
    /// a VRAM <see cref="Dx12Texture"/> (with zero CPU decompression on DirectStorage GPU GDeflate queues, or via the
    /// pooled copy-queue fallback). Returns null when not started, uncached, oversized, or queue-full.
    /// </summary>
    public StreamedRenderTile? RequestRenderTile(SmartRenderCache cache, long contentHash, int width, int height, RenderCacheTileFormat format, ulong groupTag = 1)
    {
        if (cache is null || !cache.TryGetStreamableTile(contentHash, width, height, format, out var filePath, out var header))
            return DeclineTile();
        return RequestRenderTileFile(filePath, header, groupTag, cache);
    }

    /// <summary>Streams an already-resolved <c>.hprc</c> tile file directly into VRAM.</summary>
    public StreamedRenderTile? RequestRenderTileFile(string filePath, in RenderCacheTileHeader header, ulong groupTag = 1, SmartRenderCache? ownerCache = null)
    {
        if (_disposed || string.IsNullOrEmpty(filePath) || header.ContentHash == 0)
            return DeclineTile();
        if (Path == StreamPath.Pending)
        {
            _ = StartAfterFirstFrame();
            return DeclineTile();
        }

        long generation;
        lock (_gate)
        {
            if (_inFlight.Count + _inFlightTiles.Count >= Capacity)
                return DeclineTile();
            generation = _tileGenerations.GetValueOrDefault(groupTag, 0);
        }

        var tile = new StreamedRenderTile(_gpu, filePath, header, groupTag, generation, ownerCache);
        try
        {
            if (header.RowPitch % D3D12.TexturePitchAlignment != 0
                || (header.IsPlanar && (header.ChromaRowPitch % D3D12.TexturePitchAlignment != 0 || header.ChromaOffset % D3D12.TexturePlacementAlignment != 0)))
            {
                tile.Dispose();
                return DeclineTile();
            }

            tile.MakeDestination();

            // DirectStorage DestinationMultipleSubresources requires exact GetCopyableFootprints equality on this adapter;
            // CopyQueue CopyTextureRegion accepts any 256B-pitch / 512B-offset planar layout cleanly (e.g. WARP 512B NV12 pitch).
            var direct = Path == StreamPath.DirectStorage && header.StoredBytes <= _stagingBytes && header.PayloadBytes <= _stagingBytes
                         && (ownerCache is not { Settings.RequireNvmeForDirectStorage: true } || StorageBus.IsNvme(System.IO.Path.GetDirectoryName(filePath) ?? "") || Environment.GetEnvironmentVariable("HANDPEG_DIRECTSTORAGE") == "1")
                         && FootprintMatchesTile(tile);
            if (direct ? !EnqueueRenderTileDirect(tile) : !EnqueueRenderTileCopy(tile))
            {
                tile.Dispose();
                return DeclineTile();
            }

            return tile;
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            tile.Dispose();
            return DeclineTile();
        }
    }

    /// <summary>
    /// Cancels all in-flight DirectStorage render-tile requests belonging to <paramref name="groupTag"/> (e.g. a
    /// sequence/playhead generation after a seek or edit) and marks any copy-queue tiles of that group stale.
    /// </summary>
    public void CancelRenderTiles(ulong groupTag)
    {
        lock (_gate)
        {
            _tileGenerations[groupTag] = _tileGenerations.GetValueOrDefault(groupTag, 0) + 1;
            if (_queue != 0)
                DirectStorageApi.CancelRequestsWithTag(_queue, TileGroupMask, TileTagBit | ((groupTag & 0x7FFF_FFFFUL) << 32));
        }
    }

    /// <summary>
    /// v6.1.0 audit (pending-tile UAF): the consumer gives <paramref name="tile"/> up. While its transfer may still write the texture (in
    /// flight, or quarantined after a failed copy submission) the streamer keeps it and releases it only once ITS transfer fence (DirectStorage
    /// or copy queue, never the graphics fence) passes: returns true, and the caller must neither dispose nor fence-retire it. Returns false
    /// when no transfer is outstanding: a Ready tile is the caller's to retire; a Stale or Failed one was already released here.
    /// </summary>
    public bool AbandonRenderTile(StreamedRenderTile tile)
    {
        lock (_gate)
        {
            var owned = _inFlightTiles.Contains(tile);
            for (var i = 0; !owned && i < _tileQuarantine.Count; i++)
                owned = ReferenceEquals(_tileQuarantine[i].Tile, tile);
            if (!owned)
                return false;
            tile.MarkAbandoned();
        }

        Interlocked.Increment(ref _tilesAbandoned);
        return true;
    }

    /// <summary>Tiles a consumer gave up while their transfer was still outstanding (released behind the transfer fence).</summary>
    public long TilesAbandoned => Interlocked.Read(ref _tilesAbandoned);

    /// <summary>Render-cache tiles still owned by the streamer (in flight or quarantined), abandoned ones included.</summary>
    public int OutstandingRenderTiles
    {
        get
        {
            lock (_gate)
                return _inFlightTiles.Count + _tileQuarantine.Count;
        }
    }

    /// <summary>True while <paramref name="tile"/> still belongs to its group's active generation.</summary>
    public bool IsTileCurrent(StreamedRenderTile tile)
    {
        if (_disposed || tile.Abandoned)
            return false;
        lock (_gate)
            return _tileGenerations.GetValueOrDefault(tile.GroupTag, 0) == tile.Generation;
    }

    /// <summary>
    /// Bounded wait for a streamed render tile to finish transferring and transition to <see cref="StreamState.Ready"/>
    /// via <see cref="Poll"/> (exact frames / tests). Returns true only when <see cref="StreamedRenderTile.State"/> is Ready.
    /// </summary>
    public bool WaitForTile(StreamedRenderTile tile, int timeoutMilliseconds = 5000)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (tile.State == StreamState.Pending && clock.ElapsedMilliseconds < timeoutMilliseconds)
        {
            if (tile.Fence is { } fence && tile.FenceValue != 0)
                _ = fence.Wait(tile.FenceValue, Math.Clamp(timeoutMilliseconds - (int)clock.ElapsedMilliseconds, 1, 200));
            else
                Thread.Sleep(1);
            Poll();
        }

        Poll();
        return tile.State == StreamState.Ready;
    }

    private StreamedRenderTile? DeclineTile()
    {
        Interlocked.Increment(ref _tilesDeclined);
        return null;
    }

    // Verifies the .hprc header's copyable footprints (1 plane for BGRA8/RGBA16F, 2 planes for NV12/P010) match the device's layout exactly.
    private bool FootprintMatchesTile(StreamedRenderTile tile)
    {
        var header = tile.Header;
        var desc = tile.Texture!.Desc;
        if (!header.IsPlanar)
        {
            PlacedSubresourceFootprint footprint;
            ulong total;
            _gpu.Device.GetCopyableFootprints(desc, 0, 1, 0, &footprint, null, null, &total);
            return footprint.RowPitch == header.RowPitch && total == header.PayloadBytes;
        }

        var footprints = stackalloc PlacedSubresourceFootprint[2];
        ulong totalPlanar;
        _gpu.Device.GetCopyableFootprints(desc, 0, 2, 0, footprints, null, null, &totalPlanar);
        return footprints[0].RowPitch == header.RowPitch && footprints[1].Offset == header.ChromaOffset
               && footprints[1].RowPitch == header.ChromaRowPitch && totalPlanar == header.PayloadBytes;
    }

    private bool EnqueueRenderTileDirect(StreamedRenderTile tile)
    {
        var header = tile.Header;
        if (DirectStorageApi.OpenFile(_factory, tile.FilePath, out tile.File) < 0)
            return false;

        var request = new DStorageRequest
        {
            CompressionFormat = header.Compression,
            SourceAndDestination = DStorageRequest.Kinds(DStorage.SourceFile, DStorage.DestinationMultipleSubresources),
            SourceFile = tile.File,
            SourceOffset = RenderCacheTile.HeaderBytes,
            SourceSize = header.StoredBytes,
            DestinationResource = tile.Resource,
            DestinationFirstSubresource = 0,
            UncompressedSize = header.PayloadBytes,
            CancellationTag = TileTagOf(tile.GroupTag, tile.Generation),
        };

        lock (_gate)
        {
            tile.StatusIndex = _statusNext++ % Capacity;
            tile.Fence = _fence;
            tile.FenceValue = _fence!.NextValue();
            tile.Path = StreamPath.DirectStorage;
            DirectStorageApi.EnqueueRequest(_queue, &request);
            DirectStorageApi.EnqueueStatus(_queue, _status, tile.StatusIndex);
            DirectStorageApi.EnqueueSignal(_queue, _fence.Pointer, tile.FenceValue);
            DirectStorageApi.Submit(_queue);
            _inFlightTiles.Add(tile);
        }

        Interlocked.Increment(ref _tilesDirect);
        return true;
    }

    private bool EnqueueRenderTileCopy(StreamedRenderTile tile)
    {
        if (_copyList is null)
            return false;
        tile.Path = StreamPath.CopyQueue;
        lock (_gate)
        {
            _inFlightTiles.Add(tile);
            _copies.RemoveAll(static task => task.IsCompleted);
            _copies.Add(Task.Run(() => CopyTile(tile)));
        }

        Interlocked.Increment(ref _tilesCopy);
        return true;
    }

    private void CopyTile(StreamedRenderTile tile)
    {
        try
        {
            if (!CopyFromRenderTile(tile))
                tile.SetState(StreamState.Failed);
        }
        catch (Exception ex)
        {
            if (ex is not (IOException or UnauthorizedAccessException or OutOfMemoryException or GpuException))
                AppLog.Write("A streamed render-cache tile copy failed", ex);
            tile.SetState(StreamState.Failed);
        }
    }

    private bool CopyFromRenderTile(StreamedRenderTile tile)
    {
        var header = tile.Header;
        if (_disposed || !IsTileCurrent(tile))
            return false;

        var stored = System.Buffers.ArrayPool<byte>.Shared.Rent((int)header.StoredBytes);
        try
        {
            var storedSpan = stored.AsSpan(0, (int)header.StoredBytes);
            using (var file = new FileStream(tile.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, FileOptions.SequentialScan))
            {
                file.Position = RenderCacheTile.HeaderBytes;
                if (file.ReadAtLeast(storedSpan, storedSpan.Length, throwOnEndOfStream: false) != storedSpan.Length)
                    return false;
            }

            if (header.StoredCrc32 != 0 && RenderCacheTile.ComputeCrc32(storedSpan) != header.StoredCrc32)
            {
                tile.OwnerCache?.InvalidateHash(header.ContentHash);
                return false;
            }

            // Inflate GDeflate in cached scratch first (never read back from write-combined GPU_UPLOAD/UPLOAD memory).
            var lease = _gpu.Staging.Rent(header.PayloadBytes, "HandPeg render-tile staging");
            var submitted = false;
            try
            {
                var payload = new Span<byte>(lease.Cpu, (int)header.PayloadBytes);
                if (header.IsCompressed)
                {
                    var scratch = System.Buffers.ArrayPool<byte>.Shared.Rent((int)header.PayloadBytes);
                    try
                    {
                        var inflated = scratch.AsSpan(0, (int)header.PayloadBytes);
                        var decompressed = tile.OwnerCache is { } cache
                            ? cache.DecompressPayload(storedSpan, inflated)
                            : DirectStorageGDeflateCodec.Instance.TryDecompress(storedSpan, inflated);
                        if (!decompressed)
                            return false;
                        inflated.CopyTo(payload);
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(scratch);
                    }
                }
                else
                {
                    storedSpan.CopyTo(payload);
                }

                var lumaFormat = header.IsPlanar
                    ? (header.TileFormat == RenderCacheTileFormat.P010 ? Dxgi12Format.R16Unorm : Dxgi12Format.R8Unorm)
                    : header.DxgiFormat;
                var src0 = new TextureCopyLocation
                {
                    Resource = lease.Buffer,
                    Type = TextureCopyLocation.TypePlacedFootprint,
                    FootprintOffset = 0,
                    FootprintFormat = lumaFormat,
                    FootprintWidth = (uint)header.Width,
                    FootprintHeight = (uint)header.Height,
                    FootprintDepth = 1,
                    FootprintRowPitch = header.RowPitch,
                };
                var dst0 = new TextureCopyLocation { Resource = tile.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = 0 };

                TextureCopyLocation src1 = default, dst1 = default;
                if (header.IsPlanar)
                {
                    var chromaFormat = header.TileFormat == RenderCacheTileFormat.P010 ? Dxgi12Format.R16G16Unorm : Dxgi12Format.R8G8Unorm;
                    src1 = new TextureCopyLocation
                    {
                        Resource = lease.Buffer,
                        Type = TextureCopyLocation.TypePlacedFootprint,
                        FootprintOffset = header.ChromaOffset,
                        FootprintFormat = chromaFormat,
                        FootprintWidth = (uint)((header.Width + 1) / 2),
                        FootprintHeight = (uint)((header.Height + 1) / 2),
                        FootprintDepth = 1,
                        FootprintRowPitch = header.ChromaRowPitch,
                    };
                    dst1 = new TextureCopyLocation { Resource = tile.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = 1 };
                }

                lock (_gate)
                {
                    // v6.1.0 audit: an abandoned tile is never written (its texture is released only behind this streamer's fences).
                    if (_disposed || tile.Abandoned)
                        return false;

                    _copyList!.Begin();
                    _copyList.FlushBarriers();
                    _copyList.List.CopyTextureRegion(&dst0, 0, 0, 0, &src0, null);
                    if (header.IsPlanar)
                        _copyList.List.CopyTextureRegion(&dst1, 0, 0, 0, &src1, null);

                    ulong value;
                    try
                    {
                        value = _copyList.Submit();
                    }
                    catch (Exception) when (!_copyList.IsRecording)
                    {
                        _inFlightTiles.Remove(tile);
                        _tileQuarantine.Add((tile, lease, ulong.MaxValue));
                        submitted = true;
                        throw;
                    }

                    (tile.Staging, tile.StagingPool, tile.FenceValue, tile.Fence) = (lease, _gpu.Staging, value, _gpu.Copy.Fence);
                    submitted = true;
                }

                return true;
            }
            finally
            {
                if (!submitted)
                    _gpu.Staging.Return(lease, null, 0);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(stored);
        }
    }

    private void PollRenderTiles()
    {
        List<StreamedRenderTile>? doneTiles = null;
        lock (_gate)
        {
            for (var i = _inFlightTiles.Count - 1; i >= 0; i--)
            {
                var tile = _inFlightTiles[i];
                if (tile.State == StreamState.Failed || (tile.Fence is { } fence && tile.FenceValue != 0 && fence.Completed >= tile.FenceValue))
                {
                    _inFlightTiles.RemoveAt(i);
                    (doneTiles ??= []).Add(tile);
                }
            }
        }

        if (doneTiles is null)
            return;

        foreach (var tile in doneTiles)
        {
            var failed = tile.State == StreamState.Failed;
            if (!failed && tile.Path == StreamPath.DirectStorage && tile.StatusIndex != uint.MaxValue)
                failed = !DirectStorageApi.IsComplete(_status, tile.StatusIndex) || DirectStorageApi.GetHResult(_status, tile.StatusIndex) < 0;
            tile.ReleaseTransfer();
            if (!IsTileCurrent(tile))
            {
                tile.SetState(StreamState.Stale);
                tile.Dispose();
            }
            else if (failed)
            {
                tile.OwnerCache?.InvalidateHash(tile.ContentHash);
                tile.SetState(StreamState.Failed);
                tile.Dispose();
            }
            else
            {
                tile.SetState(StreamState.Ready);
            }
        }
    }

    /// <summary>
    /// The slot's content changed or was cleared: its DirectStorage requests are cancelled and anything still in flight becomes stale
    /// (released by <see cref="Poll"/> once its fence passes).
    /// </summary>
    public void Invalidate(int slot)
    {
        if (slot is < 0 or >= CompositorProtocol.MaxResources)
            return;
        _current[slot] = int.MinValue;
        lock (_gate)
        {
            if (_queue != 0)
                DirectStorageApi.CancelRequestsWithTag(_queue, SlotMask, (ulong)(uint)slot << 32);
        }
    }

    /// <summary>True while the texture is what its slot's newest request asked for.</summary>
    public bool IsCurrent(StreamedTexture texture) => !_disposed && _current[texture.Slot] == texture.Generation;

    /// <summary>
    /// Retires finished transfers (once a frame, on the render thread): ready ones keep their texture for the caller, failed and stale ones
    /// release theirs. A failed pack is forgotten so the next bake writes it again.
    /// </summary>
    public void Poll()
    {
        ReleaseQuarantined(0);
        List<StreamedTexture>? done = null;
        lock (_gate)
        {
            for (var i = _inFlight.Count - 1; i >= 0; i--)
            {
                var texture = _inFlight[i];
                if (texture.State == StreamState.Failed || (texture.Fence is { } fence && texture.FenceValue != 0 && fence.Completed >= texture.FenceValue))
                {
                    _inFlight.RemoveAt(i);
                    (done ??= []).Add(texture);
                }
            }
        }

        if (done is not null)
        {
            foreach (var texture in done)
            {
                var failed = texture.State == StreamState.Failed;
                if (!failed && texture.Path == StreamPath.DirectStorage && texture.StatusIndex != uint.MaxValue)
                    failed = !DirectStorageApi.IsComplete(_status, texture.StatusIndex) || DirectStorageApi.GetHResult(_status, texture.StatusIndex) < 0;
                texture.ReleaseTransfer();
                if (!IsCurrent(texture))
                {
                    // Invalidated or re-requested while in flight (a cancelled request reports E_ABORT): stale, not a bad pack.
                    texture.SetState(StreamState.Stale);
                    texture.Dispose();
                }
                else if (failed)
                {
                    GpuPackStore.Forget(texture.Header.ContentHash);
                    texture.SetState(StreamState.Failed);
                    texture.Dispose();
                }
                else
                {
                    texture.SetState(StreamState.Ready);
                }
            }
        }

        PollRenderTiles();
    }

    // Review A1-3: releases the quarantined copies a signal after them on the copy queue has passed (waiting up to `timeoutMilliseconds` for
    // it), or every one once the device is removed: each lease back to the pool, each destination disposed. True when none is left.
    private bool ReleaseQuarantined(int timeoutMilliseconds)
    {
        List<(StreamedTexture Texture, Dx12StagingPool.Lease Lease)>? released = null;
        List<(StreamedRenderTile Tile, Dx12StagingPool.Lease Lease)>? releasedTiles = null;
        bool empty;
        lock (_gate)
        {
            var removed = (_quarantine.Count > 0 || _tileQuarantine.Count > 0) && _gpu.CaptureRemoval() < 0;
            ulong signal = 0;
            for (var i = _quarantine.Count - 1; i >= 0; i--)
            {
                var (texture, lease, after) = _quarantine[i];
                if (!removed && !CopyPassed(ref after, ref signal, timeoutMilliseconds))
                {
                    _quarantine[i] = (texture, lease, after);
                    timeoutMilliseconds = 0; // one bounded wait per pass
                    continue;
                }

                _quarantine.RemoveAt(i);
                (released ??= []).Add((texture, lease));
            }

            for (var i = _tileQuarantine.Count - 1; i >= 0; i--)
            {
                var (tile, lease, after) = _tileQuarantine[i];
                if (!removed && !CopyPassed(ref after, ref signal, timeoutMilliseconds))
                {
                    _tileQuarantine[i] = (tile, lease, after);
                    timeoutMilliseconds = 0;
                    continue;
                }

                _tileQuarantine.RemoveAt(i);
                (releasedTiles ??= []).Add((tile, lease));
            }

            empty = _quarantine.Count == 0 && _tileQuarantine.Count == 0;
        }

        foreach (var (texture, lease) in released ?? [])
        {
            _gpu.Staging.Return(lease, null, 0);
            texture.SetState(StreamState.Failed);
            texture.Dispose();
        }

        foreach (var (tile, lease) in releasedTiles ?? [])
        {
            _gpu.Staging.Return(lease, null, 0);
            tile.SetState(StreamState.Failed);
            tile.Dispose();
        }

        return empty;
    }

    // Whether the copy queue has passed `after`, a signal made after the quarantined copy (made now, once per pass in `signal`, when there is
    // none yet). A signal or a wait that fails leaves the copy quarantined, tried again on a later pass.
    private bool CopyPassed(ref ulong after, ref ulong signal, int timeoutMilliseconds)
    {
        try
        {
            if (after == ulong.MaxValue)
            {
                if (signal == 0)
                    signal = _gpu.Copy.Signal();
                after = signal;
            }

            return timeoutMilliseconds > 0 ? _gpu.Copy.Fence.Wait(after, timeoutMilliseconds) : _gpu.Copy.IsDone(after);
        }
        catch (GpuException)
        {
            return false;
        }
    }

    /// <summary>The DirectStorage capability bit of <see cref="ControlBlock.CapabilityFlags"/> (after the device's own Publish).</summary>
    public void Publish(ref ControlBlock control)
    {
        if (Path == StreamPath.DirectStorage && GpuDecompression)
            control.CapabilityFlags |= (long)GpuCapabilityFlags.DirectStorageGpuDecompression;
        else
            control.CapabilityFlags &= ~(long)GpuCapabilityFlags.DirectStorageGpuDecompression;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _start?.Wait(2000);
        }
        catch (AggregateException)
        {
        }

        // A copy still writing its staging lease owns it (review F9) and gives up at the _disposed check: nothing freed below is one it writes.
        Task[] copies;
        lock (_gate)
            copies = [.. _copies];
        try
        {
            if (!Task.WaitAll(copies, 2000))
                GpuNativeBreadcrumbs.Mark("D3D12", "a streamed pack copy outlived Dispose: its staging lease returns when it exits");
        }
        catch (AggregateException)
        {
        }

        StreamedTexture[] left;
        StreamedRenderTile[] leftTiles;
        lock (_gate)
        {
            left = [.. _inFlight];
            _inFlight.Clear();
            leftTiles = [.. _inFlightTiles];
            _inFlightTiles.Clear();
            if (_queue != 0)
                DirectStorageApi.CancelRequestsWithTag(_queue, 0, 0);
        }

        // What is in flight may still be written: wait (bounded) for each fence before freeing its texture.
        foreach (var texture in left)
        {
            try
            {
                if (texture.Fence is { } fence && texture.FenceValue != 0)
                    fence.Wait(texture.FenceValue, 2000);
            }
            catch (GpuException)
            {
            }

            texture.Dispose();
        }

        foreach (var tile in leftTiles)
        {
            try
            {
                if (tile.Fence is { } fence && tile.FenceValue != 0)
                    fence.Wait(tile.FenceValue, 2000);
            }
            catch (GpuException)
            {
            }

            tile.Dispose();
        }

        if (_queue != 0)
            DirectStorageApi.Close(_queue);
        Com.Release(ref _status);
        Com.Release(ref _queue);
        Com.Release(ref _factory);
        _fence?.Dispose();

        // Review A1-3: quarantined copies wait (bounded) for a signal after them; any still unproven (the device alive) keep their texture,
        // lease and the copy list that may still run to the process's exit.
        if (ReleaseQuarantined(2000))
            _copyList?.Dispose();
    }
}
