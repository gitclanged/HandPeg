using System.Runtime.InteropServices;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor;

/// <summary>
/// One decoded picture cached in VRAM (Instant Seek): one NV12 / P010 Direct3D 12 texture (<see cref="Planar"/>) whatever decoded it (the
/// native D3D12 Video decoder copies its DPB slice in; CPU and FFmpeg pictures are uploaded into the same format), its time span and colour
/// metadata. Immutable once cached: decoders never write into a cached frame, so the renderer can read it while others decode.
/// <para>D3D12 contract (Pass 6.0A): <see cref="LumaSrv"/> and <see cref="ChromaSrv"/> are persistent bindless heap indices (Dx12Bindless
/// persistent range; 0, the heap's null Texture2D, while there is no picture). The texture rests in COMMON (Dx12Usage.Common) and its GPU
/// writes have completed when the frame is cached, so readers on any queue sample it without barriers or fences and never leave it in
/// another state. A reader pins it (FrameCache pins) until the command list that reads it is submitted; the cache then recycles it only
/// once every queue has passed that point.</para>
/// </summary>
internal sealed class CachedFrame
{
    public int Source;
    public double Time;
    public double Until;

    /// <summary>Seek-landing key frame: kept longer, since fast scrubs show these.</summary>
    public bool KeyFrame;

    /// <summary>Decoded speculatively (hint, pre-roll, play-ahead): counted as a predicted hit when shown.</summary>
    public bool Ahead;

    /// <summary>The picture: NV12 (8-bit) or P010 (10-bit), <see cref="Width"/> x <see cref="Height"/>, luma plane 0 and chroma plane 1.</summary>
    public Dx12Texture? Planar;

    /// <summary>Bindless SRV of the luma plane (R8 / R16); 0 none.</summary>
    public uint LumaSrv;

    /// <summary>Bindless SRV of the interleaved chroma plane (R8G8 / R16G16, half size); 0 none.</summary>
    public uint ChromaSrv;

    /// <summary>True when the frame holds a picture.</summary>
    public bool HasPicture => LumaSrv != 0;

    /// <summary>The picture's identity for plane stamps: its luma plane's bindless index.</summary>
    public nint ViewKey => (nint)LumaSrv;
    public int Width;
    public int Height;
    public bool TenBit;
    public bool Software;
    public int Matrix = 1;
    public bool FullRange;

    /// <summary>Source transfer function (MfVideoDecoder.Transfer): 15 PQ, 16 HLG; others SDR.</summary>
    public int Transfer;
    public long Bytes;
    public long LastUsed;

    /// <summary>Insertion time (Stopwatch ticks): evicting a frame soon after insertion indicates the cache is too small.</summary>
    public long Inserted;

    /// <summary>Active render pins (the renderer pins what it draws until the frame is submitted).</summary>
    public int Pins;

    /// <summary>The residency priority last given to <see cref="Planar"/> (ID3D12Device1::SetResidencyPriority; D3D12.ResidencyNormal at birth).</summary>
    public uint Residency = D3D12.ResidencyNormal;

    /// <summary>Every queue's fence value when the frame left the cache: its texture is reused or freed only once all have passed it.</summary>
    internal GpuStamp Retired;

    /// <summary>
    /// Playhead frame of a deactivated tab, kept for reactivation (FrameCache.KeepOnly, lean parking): evicted last within
    /// FrameCache.KeptShare of the budget, first beyond it. Cleared when the tab's file re-registers (Unkeep) and on reuse.
    /// </summary>
    public bool Kept;

    /// <summary>
    /// True when <see cref="Until"/> is exact: the next frame in its run was read (FrameCache.CloseGap), FFmpeg supplied the duration to the
    /// next picture, or the stream ended after it. Otherwise the end is the container's sample duration.
    /// </summary>
    public bool Closed;

    /// <summary>Pass 6.0.3: the DecodeFrame1 output divisor the picture was decoded at (1 native; 2 or 4 a downscaled live tile).</summary>
    public int Divisor = 1;

    /// <summary>Pass 6.0.3: handed across from a secondary GPU's decode lane (FrameCache.AdoptCrossAdapter), not decoded here.</summary>
    public bool CrossAdapter;

    /// <summary>
    /// End of the span this frame covers. An open frame yields its last millisecond to the next frame: millisecond container clocks can
    /// make the next frame start before this one's stated duration ends (Matroska at 420 fps: stamps 10.686 and 10.688 s, each 2.38 ms
    /// long). Exact lookups there wait for the next frame instead of taking this one (otherwise MF HEVC returned the previous frame for one
    /// reference frame); the playing player still takes it (<see cref="Covers"/>, non-strict).
    /// </summary>
    public double CoverEnd => Closed ? Until : Math.Max(Until - OpenSlack, Time + (Until - Time) / 2);

    /// <summary>Portion of an open frame's end yielded to the next frame (seconds): one millisecond container tick.</summary>
    public const double OpenSlack = 0.001;

    /// <summary>True when the frame covers <paramref name="seconds"/>: strictly up to <see cref="CoverEnd"/>, else up to its stated end.</summary>
    public bool Covers(double seconds, bool strictly = true) => seconds >= Time - 1e-6 && seconds < (strictly ? CoverEnd : Until) - 1e-6;

    // B3 (Pass 6.0A5): a native picture's copy into Planar may still run on its decoder's copy queue when the frame is cached: that queue's
    // ID3D12Fence (a reference of the frame's own, whatever the decoder's lifetime) and the value its copy signals. The graphics queue waits
    // for it on the GPU when a lookup first hands the frame out (FrameCache.Handed); its texture is reused or freed only once it landed.
    internal nint ReadyFence;
    internal ulong ReadyValue;
    internal bool ReadyWaited;

    /// <summary>B3: the frame's picture lands when <paramref name="fence"/> reaches <paramref name="value"/> (set before the frame is cached).</summary>
    internal unsafe void Pending(nint fence, ulong value)
    {
        Landed();
        Com.AddRef(fence);
        (ReadyFence, ReadyValue, ReadyWaited) = (fence, value, false);
    }

    /// <summary>True once no copy into the frame is pending (its fence reference is dropped then; a removed device counts as landed).</summary>
    internal unsafe bool Landed()
    {
        if (ReadyFence == 0)
            return true;
        if (((delegate* unmanaged<nint, ulong>)Com.Table(ReadyFence)[ID3D12FenceSlot.GetCompletedValue])(ReadyFence) < ReadyValue)
            return false;
        Com.Release(ref ReadyFence);
        return true;
    }

    /// <summary>
    /// W1 F7: waits (CPU, bounded) for a pending copy into the frame on a decoder's private queue (FrameUploader, the native copy queue),
    /// which a device-wide WaitIdle does not cover. True once landed; a removed device counts as landed (Landed).
    /// </summary>
    internal bool WaitLanded(int milliseconds)
    {
        if (Landed())
            return true;
        var fence = ReadyFence;
        return fence != 0 && Dx12Fence.WaitRaw(fence, ReadyValue, milliseconds) && Landed();
    }

    public void Dispose()
    {
        Planar?.Dispose();
        Planar = null;
        (LumaSrv, ChromaSrv) = (0, 0);
        Com.Release(ref ReadyFence);
    }
}

/// <summary>
/// Fence values of every queue of a D3D12 device at one moment: work submitted before it is done once <see cref="IsDone"/>. Frames leave the
/// cache stamped, so a texture a submitted list still reads is neither reused for a new picture nor released.
/// </summary>
internal readonly struct GpuStamp
{
    private readonly ulong _graphics, _compute, _background, _copy;

    private GpuStamp(ulong graphics, ulong compute, ulong background, ulong copy) => (_graphics, _compute, _background, _copy) = (graphics, compute, background, copy);

    // F5 (Pass 6.0A4): the lazily made compute queues are read only when they exist (a stamp never makes an idle queue and its fence).
    public static GpuStamp Now(Dx12Device? gpu) => gpu is null ? default
        : new(gpu.Graphics.Fence.LastSignaled, gpu.ComputeSignaled, gpu.BackgroundComputeSignaled, gpu.Copy.Fence.LastSignaled);

    public bool IsDone(Dx12Device? gpu) => gpu is null || (_graphics == 0 || gpu.Graphics.Fence.Completed >= _graphics)
        && gpu.ComputeReached(_compute) && gpu.BackgroundComputeReached(_background)
        && (_copy == 0 || gpu.Copy.Fence.Completed >= _copy);
}

/// <summary>
/// A decoder's private copy queue into frame-cache textures (Pass 6.0A): DPB-to-frame copies of native D3D12 Video pictures, uploads of
/// CPU / FFmpeg pictures, and the benchmark's read-backs. Each call records, submits and waits for its copy, so a frame is whole when it is
/// cached; a private NORMAL-priority queue keeps decode copies from queueing behind (or ahead of) uploads on the device's shared Copy queue.
/// One decode lane uses it at a time.
/// </summary>
internal sealed unsafe partial class FrameUploader : IDisposable
{
    private readonly Dx12Device _gpu;
    private readonly Dx12Queue _queue;
    private readonly Dx12CommandList _list;
    private nint _upload, _readback;
    private byte* _uploadData;
    private ulong _uploadSize, _readbackSize;

    // Pass 6.0B3: the upload staging is GPU_UPLOAD (ReBAR VRAM, within the device's budget) where it can be, else UPLOAD.
    private bool _uploadGpu;

    [StructLayout(LayoutKind.Sequential)]
    private struct Box
    {
        public uint Left, Top, Front, Right, Bottom, Back;
    }

    public FrameUploader(Dx12Device gpu, string name)
    {
        _gpu = gpu;
        _queue = Dx12Queue.Create(gpu, D3D12.CommandListCopy, high: false, "Decode copy " + name);
        try
        {
            _list = Dx12CommandList.Create(gpu, _queue, "decode copy " + name);
        }
        catch
        {
            _queue.Dispose();
            throw;
        }
    }

    public Dx12Device Device => _gpu;

    /// <summary>
    /// Copies the visible <paramref name="width"/> x <paramref name="height"/> picture at (<paramref name="left"/>, <paramref name="top"/>) of a
    /// planar texture's luma and chroma subresources into <paramref name="target"/>'s planes; returns once the copy is done.
    /// </summary>
    public void CopyPlanes(nint source, uint lumaSubresource, uint chromaSubresource, Dx12Texture target, int left, int top, int width, int height)
    {
        RecordPlanes(source, lumaSubresource, chromaSubresource, target, left, top, width, height);
        Finish("Waiting for a decoded picture copy");
    }

    /// <summary>The copy queue's fence (B3, Pass 6.0A5: a cached frame's ready fence; decodes wait on it before reusing a DPB slot).</summary>
    public Dx12Fence Fence => _queue.Fence;

    /// <summary>
    /// B3 (Pass 6.0A5): records the planes' copy (as <see cref="CopyPlanes"/>) behind <paramref name="after"/> reaching
    /// <paramref name="afterValue"/> (a GPU-side wait of this queue: no CPU wait) and returns the copy's fence value without waiting for it.
    /// </summary>
    public ulong CopyPlanesAfter(nint source, uint lumaSubresource, uint chromaSubresource, Dx12Texture target, int left, int top, int width, int height,
        Dx12Fence after, ulong afterValue)
    {
        if (afterValue != 0 && after.Completed < afterValue)
            _queue.GpuWait(after, afterValue);
        RecordPlanes(source, lumaSubresource, chromaSubresource, target, left, top, width, height);
        return _list.Submit();
    }

    /// <summary>Waits (bounded) for a copy this uploader submitted.</summary>
    public void WaitFor(ulong value, string what)
    {
        if (!_queue.Fence.Wait(value, 5000))
            Dx12Queue.TimedOut(_gpu, what);
    }

    private void RecordPlanes(nint source, uint lumaSubresource, uint chromaSubresource, Dx12Texture target, int left, int top, int width, int height)
    {
        _list.Begin();
        for (var plane = 0; plane < 2; plane++)
        {
            var from = new TextureCopyLocation { Resource = source, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = plane == 0 ? lumaSubresource : chromaSubresource };
            var to = new TextureCopyLocation { Resource = target.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = (uint)plane };
            var box = new Box
            {
                Left = (uint)(left >> plane),
                Top = (uint)(top >> plane),
                Right = (uint)((left + Math.Min(width, target.Width)) >> plane),
                Bottom = (uint)((top + Math.Min(height, target.Height)) >> plane),
                Back = 1,
            };
            _list.List.CopyTextureRegion(&to, 0, 0, 0, &from, &box);
        }
    }

    /// <summary>Uploads system-memory luma and interleaved chroma rows into <paramref name="target"/>'s planes; returns once done.</summary>
    public void Upload(Dx12Texture target, byte* luma, int lumaPitch, byte* chroma, int chromaPitch, int bytesPerSample)
    {
        var layouts = stackalloc PlacedSubresourceFootprint[2];
        ulong total;
        var desc = target.Desc;
        _gpu.Device.GetCopyableFootprints(desc, 0, 2, 0, layouts, null, null, &total);
        Ensure(ref _upload, ref _uploadSize, total, D3D12.HeapTypeUpload, D3D12.StateGenericRead, upload: true);
        if (_uploadData == null)
        {
            Com.Check(new D3D12ResourceRef(_upload).Map(writeOnly: true, out var mapped), "ID3D12Resource::Map (frame upload)");
            _uploadData = (byte*)mapped;
        }

        var row = target.Width * bytesPerSample;
        for (var y = 0; y < target.Height; y++)
            Buffer.MemoryCopy(luma + (long)y * lumaPitch, _uploadData + layouts[0].Offset + (ulong)y * layouts[0].RowPitch, row, row);
        for (var y = 0; y < target.Height / 2; y++)
            Buffer.MemoryCopy(chroma + (long)y * chromaPitch, _uploadData + layouts[1].Offset + (ulong)y * layouts[1].RowPitch, row, row);

        _list.Begin();
        for (var plane = 0; plane < 2; plane++)
        {
            var from = Footprint(_upload, layouts[plane]);
            var to = new TextureCopyLocation { Resource = target.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = (uint)plane };
            _list.List.CopyTextureRegion(&to, 0, 0, 0, &from, null);
        }

        Finish("Waiting for a frame upload");
    }

    /// <summary>
    /// Uploads subresource 0 of a single-plane 2D or 3D texture (masks, curves, stills, 3D LUTs) from system memory (rows of
    /// <paramref name="rowPitch"/> bytes, slices of <paramref name="slicePitch"/>); returns once done.
    /// </summary>
    public void UploadTexture(nint resource, in ResourceDesc desc, byte* data, int rowPitch, int slicePitch)
    {
        PlacedSubresourceFootprint layout;
        uint rows;
        ulong rowBytes, total;
        _gpu.Device.GetCopyableFootprints(desc, 0, 1, 0, &layout, &rows, &rowBytes, &total);
        Ensure(ref _upload, ref _uploadSize, total, D3D12.HeapTypeUpload, D3D12.StateGenericRead, upload: true);
        if (_uploadData == null)
        {
            Com.Check(new D3D12ResourceRef(_upload).Map(writeOnly: true, out var mapped), "ID3D12Resource::Map (texture upload)");
            _uploadData = (byte*)mapped;
        }

        var bytes = (long)Math.Min(rowBytes, (ulong)Math.Max(rowPitch, 1));
        for (var z = 0u; z < Math.Max(layout.Depth, 1u); z++)
        {
            for (var y = 0u; y < rows; y++)
                Buffer.MemoryCopy(data + z * (long)slicePitch + y * (long)rowPitch, _uploadData + layout.Offset + (z * rows + y) * (ulong)layout.RowPitch, bytes, bytes);
        }

        _list.Begin();
        var from = Footprint(_upload, layout);
        var to = new TextureCopyLocation { Resource = resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = 0 };
        _list.List.CopyTextureRegion(&to, 0, 0, 0, &from, null);
        Finish("Waiting for a texture upload");
    }

    /// <summary>Reads <paramref name="source"/> back as tightly packed NV12 / P010 bytes (luma rows, then chroma rows): benchmark only.</summary>
    public byte[] ReadBack(Dx12Texture source, int bytesPerSample)
    {
        var layouts = stackalloc PlacedSubresourceFootprint[2];
        ulong total;
        var desc = source.Desc;
        _gpu.Device.GetCopyableFootprints(desc, 0, 2, 0, layouts, null, null, &total);
        Ensure(ref _readback, ref _readbackSize, total, D3D12.HeapTypeReadback, D3D12.StateCopyDest, upload: false);
        _list.Begin();
        for (var plane = 0; plane < 2; plane++)
        {
            var from = new TextureCopyLocation { Resource = source.Resource, Type = TextureCopyLocation.TypeSubresourceIndex, SubresourceIndex = (uint)plane };
            var to = Footprint(_readback, layouts[plane]);
            _list.List.CopyTextureRegion(&to, 0, 0, 0, &from, null);
        }

        Finish("Waiting for a frame read-back");
        var row = source.Width * bytesPerSample;
        var result = new byte[row * source.Height * 3 / 2];
        Com.Check(new D3D12ResourceRef(_readback).Map(writeOnly: false, out var data), "ID3D12Resource::Map (frame read-back)");
        try
        {
            var bytes = (byte*)data;
            for (var y = 0; y < source.Height; y++)
                new ReadOnlySpan<byte>(bytes + layouts[0].Offset + (ulong)y * layouts[0].RowPitch, row).CopyTo(result.AsSpan(y * row));
            for (var y = 0; y < source.Height / 2; y++)
                new ReadOnlySpan<byte>(bytes + layouts[1].Offset + (ulong)y * layouts[1].RowPitch, row).CopyTo(result.AsSpan((source.Height + y) * row));
        }
        finally
        {
            new D3D12ResourceRef(_readback).Unmap();
        }

        return result;
    }

    private static TextureCopyLocation Footprint(nint buffer, in PlacedSubresourceFootprint layout) => new()
    {
        Resource = buffer,
        Type = TextureCopyLocation.TypePlacedFootprint,
        FootprintOffset = layout.Offset,
        FootprintFormat = layout.Format,
        FootprintWidth = layout.Width,
        FootprintHeight = layout.Height,
        FootprintDepth = layout.Depth,
        FootprintRowPitch = layout.RowPitch,
    };

    private void Ensure(ref nint buffer, ref ulong size, ulong needed, uint heapType, uint state, bool upload)
    {
        if (size >= needed && buffer != 0)
            return;
        if (upload && _uploadData != null)
        {
            new D3D12ResourceRef(buffer).Unmap();
            _uploadData = null;
        }

        var capacity = Math.Max(needed, 1UL << 20);
        if (upload)
        {
            // Pass 6.0B3: rows are copied in whole sequential runs (write-combined memory, never read), so GPU_UPLOAD takes them as they are.
            _gpu.ReleaseUploadBuffer(ref buffer, size, _uploadGpu);
            size = 0;
            buffer = _gpu.CreateUploadBuffer(capacity, "HandPeg frame staging", out _uploadGpu);
            size = capacity;
            return;
        }

        Com.Release(ref buffer);
        size = 0;
        Com.Check(_gpu.Device.CreateCommittedResource(D3D12.Heap(heapType), D3D12.HeapFlagNone, D3D12.Buffer(capacity), state, null, out buffer), "CreateCommittedResource (frame staging)");
        size = capacity;
    }

    private void Finish(string what)
    {
        var value = _list.Submit();
        if (!_queue.Fence.Wait(value, 5000))
            Dx12Queue.TimedOut(_gpu, what);
    }

    public void Dispose()
    {
        if (!_queue.WaitIdle(2000) && _gpu.CaptureRemoval() >= 0)
        {
            Services.GpuNativeBreadcrumbs.Mark("D3D12", "a decode copy queue was busy at Dispose: its buffers are kept");
            return;
        }

        if (_uploadData != null)
            new D3D12ResourceRef(_upload).Unmap();
        _uploadData = null;
        _gpu.ReleaseUploadBuffer(ref _upload, _uploadSize, _uploadGpu);
        Com.Release(ref _readback);
        _list.Dispose();
        _queue.Dispose();
    }
}

/// <summary>
/// VRAM cache of every decoded frame (Instant Seek): stepping back, re-scrubbing a range, or seeking into anything decoded once costs no
/// decode. Frames per source are time-ordered (binary search). Budget comes from the client (<see cref="Services.ControlBlock.CacheBudgetRequest"/>).
/// Auto mode is game-aware: with the GPU idle, half the DXGI budget beyond this process's other usage, max 12 GB, always leaving a margin
/// free (a third of VRAM, max 8 GB: ~11 GB cache and 8 GB untouched on 24 GB); when another app consumes VRAM (DXGI budget well below
/// VRAM, e.g. a game), a small cache of 1/8 VRAM, max 3 GB. Never more than DXGI allows beside this process's other allocations
/// (IDXGIAdapter3::QueryVideoMemoryInfo, polled twice a second), so starting a game shrinks the cache immediately. Unified-memory GPUs use a
/// share of system RAM instead, 1.5 to 2.5 GB from 12 GB up (<see cref="MemoryTier"/> holds the full Auto rule).
/// <para>Adaptive: the budget starts at MemoryTier.Baseline (~2 GB) and grows 1 GB at a time, at most every 2 s, when evicted frames are
/// still needed (recently decoded, or near a shown or sought time: <see cref="MemoryTier.IsThrash"/>), up to the hardware ceiling (the rule
/// above for GPUs with over 4 GB VRAM; at 4 GB or less the rule sets both baseline and ceiling, max 4 GB) or the Settings maximum, and only
/// while DXGI caps allow. <see cref="Clear"/> (tab deactivated, project closed) resets to baseline. The free list holds at most 1/8 of the
/// budget, max 256 MB; <see cref="DropFree"/> empties it on worker trim.</para>
/// <para>Large-VRAM GPUs (<see cref="BigCard"/>, MemoryTier.IsBigCard: discrete, over 4 GB) skip the baseline: the budget is the maximum
/// from the start, filled as frames decode; deactivated tabs leave their frames here (DecoderPool parks their serials so reactivation finds
/// them), evicted LRU as the next tab needs room.</para>
/// Over budget, frames farthest from every time of interest (shown, hinted, pre-rolled) go first, key frames last, and held ranges (first
/// frames of upcoming cuts) after everything else. Textures are reused by size and format. The budget is a ceiling, never a reservation:
/// only decoded frames occupy memory, so an idle editor holds none.
/// <para>Threads: decode lanes insert, the renderer looks up and pins; one lock held for microseconds.</para>
/// </summary>
internal sealed unsafe partial class FrameCache : IDisposable
{
    private const long MinBudget = 96L << 20;
    private const long WindowsHeadroom = 256L << 20;

    // DXGI budget share below which another app is assumed to be using the GPU (rest of the Auto rule in MemoryTier).
    private const double FreeCardShare = 0.7;

    // VRAM also counts against system commit (RAM + page file): a 12 GB cache plus a game and a 4 GB page file exhausted a 52 GB limit on a
    // 24 GB GPU, killing the worker and then the editor. Minimum commit left for everything else, as a share of the limit.
    private const long LeastCommitLeft = 3L << 30, MostCommitLeft = 8L << 30;
    private const int CommitShare = 8;

    private readonly GpuDevice _gpu;

    // The D3D12 device the frames live on (GpuDevice.CreateD3D12); null on a legacy device, where Rent refuses.
    private readonly Dx12Device? _gpu12;
    private readonly object _gate = new();
    private readonly Dictionary<int, List<CachedFrame>> _bySource = [];
    private readonly List<CachedFrame> _free = [];
    private readonly List<(int Source, double Seconds, double Weight)> _interests = [];
    private readonly List<(int Source, double From, double To)> _held = [];
    private readonly long _dedicated;

    // Unified-memory GPU (GpuDevice.UnifiedMemory) and total physical RAM: inputs to the Auto rule.
    private readonly bool _unified;
    private readonly long _physical;

    // Large-VRAM GPU (MemoryTier.IsBigCard) and the goldens' override (BigCardForTests): -1 none, 0 no, 1 yes.
    private readonly bool _bigCard;
    private int _bigCardForTests = -1;
    private nint _adapter3;
    private long _requested;
    private long _budget;
    private long _windowsRoom = long.MaxValue;
    private long _commitRoom = long.MaxValue;

    // Unified memory only: cache allowance from available system RAM (MemoryTier.UnifiedRoom).
    private long _physicalRoom = long.MaxValue;

    // Last-polled DXGI budget beyond this process's other usage; 0 until first polled.
    private long _freeOnCard;
    private bool _cardBusy;
    private long _bytes;
    private long _freeBytes;
    private long _use;
    private long _nextBudgetCheck;
    private bool _disabled;

    // Adaptive budget: growth steps above baseline, last growth time (Stopwatch ticks; 0 = never), and the last computed baseline,
    // maximum and ceiling (published for the Settings readout).
    private int _steps;
    private long _lastGrown;
    private long _baseline;
    private long _maximum;
    private long _ceiling;

    // Goldens' small-scale override (ScaleForTests): byte-sized baseline, ceiling and step instead of GB, with a test clock.
    private (long Baseline, long Ceiling, long Step)? _scale;
    private Func<long> _clock = System.Diagnostics.Stopwatch.GetTimestamp;

    // Forgotten source serials (never reused): a lane still decoding one may insert after Forget, leaving an orphan until eviction, so
    // such inserts are rejected. Tracks the newest ForgottenKept.
    private const int ForgottenKept = 1024;
    private readonly HashSet<int> _forgotten = [];
    private readonly Queue<int> _forgottenOrder = new();

    public FrameCache(GpuDevice gpu)
    {
        _gpu = gpu;
        _gpu12 = gpu.D3D12;
        _dedicated = gpu.DedicatedVideoMemory;
        _adapter3 = Adapter3Of(gpu.AdapterLuid);

        (_unified, _physical) = (gpu.UnifiedMemory, SystemCommit.PhysicalMemory());
        _bigCard = MemoryTier.IsBigCard(gpu.IsWarp, _unified, _dedicated);
        SetBudget(0);
    }

    /// <summary>Effective budget (bytes): the client's request clamped by DXGI, commit and RAM limits.</summary>
    public long BudgetBytes => Volatile.Read(ref _budget);

    public long Bytes => Volatile.Read(ref _bytes);

    /// <summary>Free list size (bytes): retired frames kept for reuse, excluded from <see cref="Bytes"/>.</summary>
    public long FreeBytes => Volatile.Read(ref _freeBytes);

    /// <summary>Current growth limit (bytes): hardware ceiling, or the Settings maximum when lower (MemoryTier.Maximum).</summary>
    public long MaximumBytes => Volatile.Read(ref _maximum);

    /// <summary>Current hardware ceiling (bytes, MemoryTier.Ceiling): Auto's upper bound.</summary>
    public long CeilingBytes => Volatile.Read(ref _ceiling);

    /// <summary>Growth steps above baseline (0 after <see cref="Clear"/>; always 0 on large-VRAM GPUs).</summary>
    public int GrowSteps => Volatile.Read(ref _steps);

    /// <summary>
    /// True for large-VRAM GPUs (MemoryTier.IsBigCard: discrete, over 4 GB): the budget is the maximum immediately and deactivated tabs
    /// keep their frames (CompositorWorker.TrimEmptiesCache, DecoderPool parked sources). Fixed for the cache lifetime except in goldens
    /// (<see cref="BigCardForTests"/>).
    /// </summary>
    public bool BigCard => Volatile.Read(ref _bigCardForTests) is var forced && forced >= 0 ? forced == 1 : _bigCard;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                var count = 0;
                foreach (var list in _bySource.Values)
                    count += list.Count;
                return count;
            }
        }
    }

    public long Evictions { get; private set; }

    /// <summary>False when the client disabled the cache: it then keeps the minimum (<see cref="MinBudget"/>).</summary>
    public bool Enabled => !_disabled;

    /// <summary>Applies the client's request: 0 = auto, -1 = off, else bytes.</summary>
    public void SetBudget(long requested)
    {
        lock (_gate)
        {
            _requested = requested;
            _disabled = requested < 0;
            SetBudgetLocked();
        }
    }

    /// <summary>Commit allowance for the cache: current holdings plus remaining commit, minus the margin reserved for everything else.</summary>
    /// <param name="held">Bytes the cache holds now (releasable).</param>
    /// <param name="commitLeft">Remaining system commit, bytes.</param>
    /// <param name="commitLimit">Commit limit (RAM + page file).</param>
    public static long CommitRoom(long held, long commitLeft, long commitLimit) =>
        Math.Max(held + commitLeft - Math.Clamp(commitLimit / CommitShare, LeastCommitLeft, MostCommitLeft), 0);

    /// <summary>
    /// Polls the DXGI VRAM budget and remaining commit at most twice a second, shrinking the cache when either drops. Called every worker
    /// turn, drawing or not, to react to a game starting while the editor is paused.
    /// </summary>
    public void CheckWindowsBudget(long nowTicks)
    {
        if (nowTicks < Volatile.Read(ref _nextBudgetCheck))
            return;
        Volatile.Write(ref _nextBudgetCheck, nowTicks + System.Diagnostics.Stopwatch.Frequency / 2);
        CheckCommit();
        UpdateResidency();
        if (_adapter3 == 0 || !QueryLocalMemory(_adapter3, out var info))
            return;

        // Pass 6.0B3: GPU_UPLOAD (pinned VRAM) is reserved only while the DXGI budget keeps its floor free (Dx12Device.TryReserveGpuUpload).
        if (_gpu12 is { } d3d12)
            d3d12.LocalFreeBytes = Math.Max((long)info.Budget - (long)info.CurrentUsage, 0);

        // Cache room: DXGI budget minus this process's other usage, minus headroom.
        var others = (long)info.CurrentUsage - Volatile.Read(ref _bytes) - Volatile.Read(ref _freeBytes);
        var room = Math.Max((long)info.Budget - Math.Max(others, 0) - WindowsHeadroom, 0);
        var busy = _dedicated > 0 && (long)info.Budget < _dedicated * FreeCardShare;
        var free = Math.Max((long)info.Budget - Math.Max(others, 0), 0);
        lock (_gate)
        {
            if (Math.Abs(room - _windowsRoom) < (16L << 20) && busy == _cardBusy && Math.Abs(free - _freeOnCard) < (64L << 20))
                return;
            (_windowsRoom, _cardBusy, _freeOnCard) = (room, busy, free);
            SetBudgetLocked();
        }
    }

    private void CheckCommit()
    {
        if (!SystemCommit.TryRead(out var left, out var limit, out var availablePhysical))
            return;

        lock (_gate)
        {
            var room = CommitRoom(_bytes + _freeBytes, left, limit);
            var physicalRoom = _unified && _scale is null ? MemoryTier.UnifiedRoom(_bytes + _freeBytes, availablePhysical, _physical) : long.MaxValue;
            if (Math.Abs(room - _commitRoom) < (64L << 20) && Math.Abs(physicalRoom - _physicalRoom) < (64L << 20))
                return;
            (_commitRoom, _physicalRoom) = (room, physicalRoom);
            SetBudgetLocked();
        }
    }

    private void SetBudgetLocked()
    {
        _budget = BudgetLocked(_steps);
        TrimLocked(mayGrow: false);
    }

    /// <summary>
    /// Budget after <paramref name="steps"/> growth steps: baseline plus growth, capped by the maximum (hardware ceiling or client request)
    /// and by DXGI, commit and RAM limits. Off means the minimum: shown frames and a few around them (any less and two layers of one file at
    /// two times would evict each other's frames forever).
    /// </summary>
    private long BudgetLocked(int steps)
    {
        var warp = _gpu.IsWarp;
        var baseline = _scale?.Baseline ?? MemoryTier.Baseline(warp, _unified, _dedicated, _physical, _cardBusy, _freeOnCard);
        var ceiling = _scale?.Ceiling ?? MemoryTier.Ceiling(warp, _unified, _dedicated, _physical, _cardBusy, _freeOnCard);
        var maximum = MemoryTier.Maximum(_requested, ceiling);
        (_baseline, _ceiling) = (baseline, ceiling);
        Volatile.Write(ref _maximum, _disabled ? MinBudget : maximum);
        var wanted = _disabled ? MinBudget : MemoryTier.Budget(BigCard, baseline, steps, maximum, _scale?.Step ?? MemoryTier.GrowStep);
        var least = _scale is { } scale ? Math.Min(scale.Baseline, MinBudget) : MinBudget;
        Volatile.Write(ref _capReason, CapOf(_disabled, wanted, _windowsRoom, _commitRoom, _physicalRoom));
        return Math.Max(Math.Min(Math.Min(Math.Min(wanted, _windowsRoom), _commitRoom), _physicalRoom), least);
    }

    /// <summary>Budget cap reasons (<see cref="CapReason"/>, ControlBlock.CacheBudgetCap): what limits the effective budget now.</summary>
    public const int CapAuto = 0, CapOff = 1, CapDxgi = 2, CapCommit = 3, CapRam = 4;

    // Cap reason of the last computed budget (CapAuto...CapRam).
    private int _capReason;

    /// <summary>What limits the effective budget now: <see cref="CapAuto"/> (the rule or Settings maximum), off, DXGI, commit or RAM.</summary>
    public int CapReason => Volatile.Read(ref _capReason);

    /// <summary>
    /// Cap reason of a budget: off when disabled, else the tightest of the DXGI, commit and RAM rooms below <paramref name="wanted"/>,
    /// else auto. Pure.
    /// </summary>
    internal static int CapOf(bool disabled, long wanted, long windowsRoom, long commitRoom, long physicalRoom)
    {
        if (disabled)
            return CapOff;
        var tightest = Math.Min(Math.Min(windowsRoom, commitRoom), physicalRoom);
        if (tightest >= wanted)
            return CapAuto;
        return tightest == windowsRoom ? CapDxgi : tightest == commitRoom ? CapCommit : CapRam;
    }

    /// <summary>Log name of a cap reason: off, dxgi, commit, ram or auto. Pure.</summary>
    public static string CapName(int cap) => cap switch
    {
        CapOff => "off",
        CapDxgi => "dxgi",
        CapCommit => "commit",
        CapRam => "ram",
        _ => "auto",
    };

    /// <summary>
    /// Grows one step when allowed (MemoryTier.MayGrow: below maximum, 2 s since the last) and the caps let the budget actually rise; false
    /// otherwise (unchanged).
    /// </summary>
    private bool TryGrowLocked(long now)
    {
        if (_disabled || BigCard)
            return false;
        var since = _lastGrown == 0 ? double.PositiveInfinity : (now - _lastGrown) / (double)System.Diagnostics.Stopwatch.Frequency;
        if (!MemoryTier.MayGrow(_baseline, _steps, _maximum, since, _scale?.Step ?? MemoryTier.GrowStep))
            return false;
        var grown = BudgetLocked(_steps + 1);
        if (grown <= _budget)
            return false;
        (_budget, _lastGrown) = (grown, now);
        Volatile.Write(ref _steps, _steps + 1);
        return true;
    }

    /// <summary>
    /// Goldens: runs the adaptive rule with MB-scale baseline, ceiling and step and a test clock, so growth is observable without GB of
    /// frames or seconds of waiting. Never called by HandPeg.
    /// </summary>
    internal void ScaleForTests(long baseline, long ceiling, long step, Func<long> clock)
    {
        lock (_gate)
        {
            (_scale, _clock) = ((baseline, ceiling, step), clock);
            (_windowsRoom, _commitRoom) = (long.MaxValue, long.MaxValue);
            SetBudgetLocked();
        }
    }

    /// <summary>
    /// Goldens: forces the large-VRAM rule (true: maximum immediately, frames kept across tab deactivation), the baseline rule (false), or the
    /// actual GPU's (null). Never called by HandPeg.
    /// </summary>
    internal void BigCardForTests(bool? big)
    {
        lock (_gate)
        {
            Volatile.Write(ref _bigCardForTests, big is { } forced ? forced ? 1 : 0 : -1);
            SetBudgetLocked();
        }
    }

    // ----- Insertion and lookup -----

    /// <summary>
    /// Rents a frame of this size and format with its NV12 / P010 texture (reused from the free list once the GPU is done with it), not yet
    /// cached. <paramref name="software"/> records who fills it (CPU upload or GPU copy); both write the same texture format.
    /// </summary>
    public CachedFrame Rent(int width, int height, bool tenBit, bool software)
    {
        lock (_gate)
        {
            for (var i = _free.Count - 1; i >= 0; i--)
            {
                var free = _free[i];
                if (free.Width == width && free.Height == height && free.TenBit == tenBit && Settled(free))
                {
                    free.Software = software;
                    free.ReadyWaited = false;
                    _free.RemoveAt(i);
                    _freeBytes -= free.Bytes;
                    free.KeyFrame = free.Ahead = free.Kept = free.CrossAdapter = false;
                    (free.Pins, free.Divisor) = (0, 1);
                    return free;
                }
            }
        }

        var gpu = _gpu12 ?? throw new GpuException(Com.Unsupported, "No Direct3D 12 device");
        SweepDying();

        // A2 (Pass 6.0A4): bindless slots are the cache's second budget: below the headroom its least recently used frames go first, and a
        // full range asks the cache (RelievePersistent) before an allocation fails.
        gpu.Descriptors.RelievePersistent ??= RelieveSlots;
        // F4: relief overshoots the headroom by Dx12Bindless.ReliefBatch slots, so one scan and sort serves ~128 decodes, not one.
        if (gpu.Descriptors.PersistentFree < Dx12Bindless.PersistentHeadroom)
            RelieveSlots(Dx12Bindless.PersistentHeadroom + Dx12Bindless.ReliefBatch);
        var frame = new CachedFrame { Width = width, Height = height, TenBit = tenBit, Software = software };
        frame.Planar = Dx12Texture.Create(gpu, width, height, tenBit ? Dxgi12Format.P010 : Dxgi12Format.Nv12, D3D12.ResourceFlagNone, Dx12Usage.Common);
        (frame.LumaSrv, frame.ChromaSrv) = (frame.Planar.Srv, frame.Planar.ChromaSrv);
        frame.Bytes = (long)width * height * 3 / 2 * (tenBit ? 2 : 1);
        return frame;
    }

    /// <summary>Returns an unused rented frame to the free list.</summary>
    public void Return(CachedFrame frame)
    {
        lock (_gate)
            FreeLocked(frame);
    }

    /// <summary>
    /// Caches a decoded frame (replacing one at the same time), then trims to budget, growing it first when evictees are still needed.
    /// Frames of a source forgotten meanwhile (a lane still decoding it) go straight to the free list.
    /// </summary>
    public void Insert(CachedFrame frame)
    {
        lock (_gate)
        {
            // Pass 6.0.3: nor is a downscaled picture coarser than its source now wants (a lane that decoded it before the snap back).
            if (_forgotten.Contains(frame.Source) || TooCoarseLocked(frame))
            {
                FreeLocked(frame);
                return;
            }

            frame.LastUsed = ++_use;
            frame.Inserted = _clock();
            if (!_bySource.TryGetValue(frame.Source, out var list))
                _bySource[frame.Source] = list = [];

            var at = IndexAtOrAfter(list, frame.Time - 1e-6);
            if (at < list.Count && Math.Abs(list[at].Time - frame.Time) < 1e-6)
            {
                var old = list[at];
                frame.KeyFrame |= old.KeyFrame;

                // Same frame decoded again (seek back over it): keep the end learned from its run.
                if (old.Closed && !frame.Closed)
                    (frame.Until, frame.Closed) = (old.Until, true);
                list[at] = frame;
                Retire(old);
            }
            else
            {
                list.Insert(at, frame);
            }

            _bytes += frame.Bytes;
            if (_bytes > _budget)
                TrimLocked(mayGrow: !BigCard);
        }
    }

    /// <summary>Makes the source's last frame open-ended (stream ended after it, so later times show it).</summary>
    public void HoldLastFrame(int source, double time)
    {
        lock (_gate)
        {
            if (_bySource.TryGetValue(source, out var list) && list.Count > 0 && Math.Abs(list[^1].Time - time) < 1e-6)
                (list[^1].Until, list[^1].Closed) = (double.PositiveInfinity, true);
        }
    }

    /// <summary>
    /// The frame covering <paramref name="seconds"/>, pinned (call <see cref="Unpin"/>); null when not yet decoded. Non-strict (the playing
    /// player) lets an open frame cover its full stated duration.
    /// </summary>
    public CachedFrame? Exact(int source, double seconds, bool strictly = true)
    {
        lock (_gate)
        {
            if (!_bySource.TryGetValue(source, out var list) || list.Count == 0)
                return null;
            var at = IndexAtOrBefore(list, seconds + 1e-6);
            if (at < 0 || !list[at].Covers(seconds, strictly))
                return null;
            var frame = list[at];
            frame.Pins++;
            frame.LastUsed = ++_use;
            Handed(frame);
            return frame;
        }
    }

    /// <summary>
    /// True when a frame at exactly this time is cached (a decoder passing over it need not copy it again); marks it as a key frame if so.
    /// </summary>
    public bool HasFrameAt(int source, double time, bool keyFrame)
    {
        lock (_gate)
        {
            if (!_bySource.TryGetValue(source, out var list) || list.Count == 0)
                return false;
            var at = IndexAtOrBefore(list, time + 1e-6);
            if (at < 0 || Math.Abs(list[at].Time - time) > 1e-6)
                return false;
            list[at].KeyFrame |= keyFrame;
            return true;
        }
    }

    /// <summary>
    /// For an uncovered time just before the frame at <paramref name="frameTime"/> (VFR gap or decoder-dropped frame), moves that frame's
    /// start back to cover it, so it is never re-decoded. Only across gaps up to <paramref name="maxGap"/> seconds; the previous frame is
    /// never stretched (that let a key frame cover a whole undecoded range, freezing exports between key frames). False when unchanged.
    /// </summary>
    public bool StretchBack(int source, double frameTime, double seconds, double maxGap)
    {
        lock (_gate)
        {
            if (!_bySource.TryGetValue(source, out var list))
                return false;
            var at = IndexAtOrBefore(list, frameTime + 1e-6);
            if (at < 0 || Math.Abs(list[at].Time - frameTime) > 1e-6 || seconds >= frameTime || frameTime - seconds > maxGap)
                return false;
            if (at > 0 && list[at - 1].Until > seconds + 1e-6)
                return false;
            list[at].Time = seconds;
            return true;
        }
    }

    /// <summary>
    /// For two consecutively decoded frames (same run, no seek), the first lasts until the second starts regardless of its stated duration.
    /// Matroska's millisecond clock leaves gaps durations do not cover (420 fps: frames at 0, 2, 5, 7 ms, each 2.38 ms), which would be
    /// re-decoded repeatedly, and lets durations overrun the next frame (frames at 2 and 4 ms), which are trimmed. Extended only across gaps
    /// up to <paramref name="maxGap"/> seconds (a dropped frame or two), never over a hole; either way the end becomes exact
    /// (<see cref="CachedFrame.Closed"/>).
    /// </summary>
    public void CloseGap(int source, double earlier, double later, double maxGap)
    {
        if (!(later > earlier))
            return;
        lock (_gate)
        {
            if (!_bySource.TryGetValue(source, out var list) || list.Count == 0)
                return;
            var at = IndexAtOrBefore(list, earlier + 1e-6);
            if (at < 0 || Math.Abs(list[at].Time - earlier) > 1e-6)
                return;
            if (at + 1 < list.Count && list[at + 1].Time < later - 1e-6)
                return;
            var frame = list[at];
            if (frame.Until > later + 1e-9 || frame.Until < later - 1e-9 && later - earlier <= maxGap)
                frame.Until = later;
            frame.Closed = true;
        }
    }

    /// <summary>
    /// The cached frame preceding <paramref name="frame"/>, pinned (motion reference); null when none within <paramref name="maxGap"/>
    /// seconds. Cache-only: nothing is decoded for it, so the shutter never makes a frame late.
    /// </summary>
    public CachedFrame? Before(CachedFrame frame, double maxGap)
    {
        lock (_gate)
        {
            if (!_bySource.TryGetValue(frame.Source, out var list) || list.Count == 0)
                return null;
            var at = IndexAtOrBefore(list, frame.Time + 1e-6);
            if (at < 1 || !ReferenceEquals(list[at], frame) || frame.Time - list[at - 1].Time > maxGap)
                return null;
            var before = list[at - 1];
            before.Pins++;
            before.LastUsed = ++_use;
            Handed(before);
            return before;
        }
    }

    /// <summary>True when a frame covering <paramref name="seconds"/> is cached (no pin).</summary>
    public bool Has(int source, double seconds)
    {
        lock (_gate)
        {
            if (!_bySource.TryGetValue(source, out var list) || list.Count == 0)
                return false;
            var at = IndexAtOrBefore(list, seconds + 1e-6);
            return at >= 0 && list[at].Covers(seconds);
        }
    }

    /// <summary>
    /// Stand-in frame, pinned: the nearest cached frame (preferring the latest at or before the time unless the next is much closer), or
    /// <paramref name="fallback"/> (the layer's last shown frame) when nearer still. Null only when nothing is decoded and no fallback exists.
    /// </summary>
    public CachedFrame? Nearest(int source, double seconds, CachedFrame? fallback)
    {
        lock (_gate)
        {
            CachedFrame? best = null;
            var bestDistance = double.PositiveInfinity;
            if (_bySource.TryGetValue(source, out var list) && list.Count > 0)
            {
                var at = IndexAtOrBefore(list, seconds);
                if (at >= 0)
                    (best, bestDistance) = (list[at], seconds - list[at].Time);
                if (at + 1 < list.Count && list[at + 1].Time - seconds < bestDistance * 0.5)
                    (best, bestDistance) = (list[at + 1], list[at + 1].Time - seconds);
            }

            if (fallback is { } held && held.Source == source && IsHeld(held) && Math.Abs(held.Time - seconds) < bestDistance)
                best = held;
            if (best is null)
                return null;
            best.Pins++;
            best.LastUsed = ++_use;
            Handed(best);
            return best;
        }
    }

    /// <summary>
    /// B3 (Pass 6.0A5): a frame handed to a reader while its native copy still runs makes the graphics queue (the renderer's) wait for that
    /// copy on the GPU before the lists that draw it, once per frame; nothing waits on the CPU, and a landed copy costs nothing.
    /// </summary>
    private void Handed(CachedFrame frame)
    {
        if (frame.ReadyWaited || frame.Landed() || _gpu12 is not { } gpu)
            return;
        gpu.Graphics.GpuWait(frame.ReadyFence, frame.ReadyValue, "ID3D12CommandQueue::Wait (cached frame copy)");
        frame.ReadyWaited = true;
    }

    // B3: a frame's texture is reused or freed once every queue passed its last read (Retired) and its own copy landed.
    private bool Settled(CachedFrame frame) => frame.Retired.IsDone(_gpu12) && frame.Landed();

    private bool IsHeld(CachedFrame frame) =>
        _bySource.TryGetValue(frame.Source, out var list) && list.Count > 0 && IndexAtOrBefore(list, frame.Time + 1e-6) is var at && at >= 0 && ReferenceEquals(list[at], frame);

    public void Unpin(CachedFrame frame)
    {
        lock (_gate)
        {
            if (frame.Pins > 0)
                frame.Pins--;
        }
    }

    /// <summary>
    /// Evicts a removed or changed source's frames (pinned ones are released when unpinned). Its serial is never reused, so later inserts
    /// for it (from a lane still decoding) are rejected.
    /// </summary>
    public void Forget(int source)
    {
        lock (_gate)
        {
            if (_forgotten.Add(source))
            {
                _forgottenOrder.Enqueue(source);
                if (_forgottenOrder.Count > ForgottenKept)
                    _forgotten.Remove(_forgottenOrder.Dequeue());
            }

            if (!_bySource.Remove(source, out var list))
                return;
            foreach (var frame in list)
                Retire(frame);
        }
    }

    // Bytes of frames kept at background tabs' playheads (KeepOnly), under the gate.
    private long _keptBytes;

    /// <summary>Bytes held by frames kept at background tabs' playheads (<see cref="KeepOnly"/>).</summary>
    public long KeptBytes => Volatile.Read(ref _keptBytes);

    /// <summary>
    /// Share of <paramref name="budget"/> background-tab playhead frames may hold before being evicted first (bytes): max(96 MB, budget / 8),
    /// never above budget / 4, so a shrinking budget leaves most of it to the active tab.
    /// </summary>
    internal static long KeptShare(long budget) => Math.Min(Math.Max(96L << 20, budget / 8), budget / 4);

    /// <summary>
    /// Lean parking (tab deactivated on unified memory or battery): keeps only a source's frames covering <paramref name="spans"/> (up to
    /// <paramref name="mostPerSpan"/> per span from its start), marked <see cref="CachedFrame.Kept"/> (evicted last); all other frames of the
    /// source are evicted now. Returns bytes kept (0 = none).
    /// </summary>
    public long KeepOnly(int source, ReadOnlySpan<(double From, double To)> spans, int mostPerSpan = 3)
    {
        lock (_gate)
        {
            if (!_bySource.TryGetValue(source, out var list))
                return 0;

            var keep = new HashSet<CachedFrame>(ReferenceEqualityComparer.Instance);
            foreach (var (from, to) in spans)
            {
                var taken = 0;
                for (var i = Math.Max(IndexAtOrBefore(list, from + 1e-6), 0); i < list.Count && taken < mostPerSpan; i++)
                {
                    var frame = list[i];
                    if (frame.Time > to + 1e-6)
                        break;
                    if (frame.Until <= from + 1e-6)
                        continue;
                    keep.Add(frame);
                    taken++;
                }
            }

            var kept = 0L;
            for (var i = list.Count - 1; i >= 0; i--)
            {
                var frame = list[i];
                if (keep.Contains(frame))
                {
                    if (!frame.Kept)
                        (frame.Kept, _keptBytes) = (true, _keptBytes + frame.Bytes);
                    kept += frame.Bytes;
                    continue;
                }

                list.RemoveAt(i);
                Retire(frame);
            }

            if (list.Count == 0)
                _bySource.Remove(source);
            return kept;
        }
    }

    /// <summary>Un-parks a source (tab reactivated): its kept frames become ordinary cache entries.</summary>
    public void Unkeep(int source)
    {
        lock (_gate)
        {
            if (!_bySource.TryGetValue(source, out var list))
                return;
            foreach (var frame in list)
                Unmark(frame);
        }
    }

    // Clears a frame's background-tab keep mark (under the gate).
    private void Unmark(CachedFrame frame)
    {
        if (!frame.Kept)
            return;
        frame.Kept = false;
        _keptBytes -= frame.Bytes;
    }

    /// <summary>
    /// Evicts every frame (Settings Clear, project closed, tab deactivated except on large-VRAM GPUs; pinned frames go when unpinned), empties
    /// the free list and resets the budget to baseline (large-VRAM GPUs stay at the maximum).
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            foreach (var list in _bySource.Values)
            {
                foreach (var frame in list)
                    Retire(frame);
            }

            _bySource.Clear();
            foreach (var free in _free)
                Bury(free);
            _free.Clear();
            _freeBytes = 0;
            Volatile.Write(ref _steps, 0);
            _lastGrown = 0;
            SetBudgetLocked();
        }
    }

    /// <summary>
    /// Worker trim: disposes the free list and unpinned orphans (frames retired while drawn). Cached frames stay. Returns bytes released.
    /// </summary>
    public long DropFree()
    {
        lock (_gate)
        {
            var dropped = _freeBytes;
            foreach (var free in _free)
                Bury(free);
            _free.Clear();
            _freeBytes = 0;
            for (var i = _orphans.Count - 1; i >= 0; i--)
            {
                if (_orphans[i].Pins == 0)
                {
                    dropped += _orphans[i].Bytes;
                    _orphans[i].Retired = GpuStamp.Now(_gpu12);
                    Bury(_orphans[i]);
                    _orphans.RemoveAt(i);
                }
            }

            SweepDyingLocked();
            return dropped;
        }
    }

    /// <summary>Sets times of interest (shown, hinted, pre-rolled): nearby frames are kept, the farthest evicted first.</summary>
    public void SetInterests(ReadOnlySpan<(int Source, double Seconds, double Weight)> interests)
    {
        lock (_gate)
        {
            _interests.Clear();
            foreach (var interest in interests)
                _interests.Add(interest);
        }
    }

    /// <summary>
    /// Sets held ranges (first frames of upcoming cuts, until their hints are removed): evicted only after every other frame.
    /// </summary>
    public void SetHeld(List<(int Source, double From, double To)> held)
    {
        lock (_gate)
        {
            _held.Clear();
            _held.AddRange(held);
        }
    }

    /// <summary>True when a frame lies in a held range (under the lock).</summary>
    private bool IsHeldStretch(int source, CachedFrame frame)
    {
        foreach (var (heldSource, from, to) in _held)
        {
            if (heldSource == source && frame.Until > from + 1e-6 && frame.Time < to)
                return true;
        }

        return false;
    }

    /// <summary>True when frames cover <paramref name="from"/> to <paramref name="to"/> contiguously (an ambient window decoded).</summary>
    public bool Covers(int source, double from, double to)
    {
        lock (_gate)
        {
            if (!_bySource.TryGetValue(source, out var list) || list.Count == 0)
                return false;
            var at = IndexAtOrBefore(list, from + 1e-6);
            if (at < 0 || !list[at].Covers(from))
                return false;
            for (; at + 1 < list.Count; at++)
            {
                if (list[at].Until >= to - 1e-6)
                    return true;
                if (list[at + 1].Time > list[at].Until + 1e-3)
                    return false;
            }

            return list[at].Until >= to - 1e-6;
        }
    }

    // ----- Eviction -----

    /// <summary>
    /// Enforces the budget and free-list cap. With <paramref name="mayGrow"/> (just inserted), if evictees are still needed
    /// (MemoryTier.IsThrash) the budget grows a step first when the rule and DXGI allow.
    /// </summary>
    private void TrimLocked(bool mayGrow)
    {
        var freeCap = MemoryTier.FreeListCap(_budget);
        if (_bytes <= _budget && _freeBytes <= freeCap)
            return;

        // Free list first (unneeded), then the least valuable frames until usage drops to 90 % of budget.
        while (_free.Count > 0 && (_freeBytes > freeCap || _bytes + _freeBytes > _budget))
        {
            var free = _free[^1];
            _free.RemoveAt(_free.Count - 1);
            _freeBytes -= free.Bytes;
            Bury(free); // B3: a copy into it may still be landing
        }

        if (_bytes <= _budget)
            return;

        var scored = new List<(double Score, CachedFrame Frame, List<CachedFrame> List, double Near)>();
        List<(double Score, CachedFrame Frame, List<CachedFrame> List, double Near)>? kept = null;
        var unwanted = 0;
        foreach (var (source, list) in _bySource)
        {
            foreach (var frame in list)
            {
                if (frame.Pins > 0)
                    continue;

                // Background-tab playhead frames, LRU first: placed after the others below.
                if (frame.Kept)
                {
                    (kept ??= []).Add((-3 - 1.0 / (1 + (_use - frame.LastUsed)), frame, list, double.PositiveInfinity));
                    continue;
                }

                var (distance, near) = (double.PositiveInfinity, double.PositiveInfinity);
                foreach (var (interestSource, seconds, weight) in _interests)
                {
                    if (interestSource == source)
                    {
                        var away = Math.Abs(frame.Time - seconds);
                        (distance, near) = (Math.Min(distance, away / Math.Max(weight, 0.05)), Math.Min(near, away));
                    }
                }

                // Unwanted sources first (LRU); key frames survive 4x longer; held-range frames last.
                var score = double.IsPositiveInfinity(distance) ? 1e9 + (_use - frame.LastUsed) : distance;
                if (frame.KeyFrame)
                    score /= 4;
                if (_held.Count > 0 && IsHeldStretch(source, frame))
                    score = -1 - 1 / (1 + score);
                else if (double.IsPositiveInfinity(distance))
                    unwanted++;
                scored.Add((score, frame, list, near));
            }
        }

        scored.Sort(static (a, b) => b.Score.CompareTo(a.Score));

        // Kept frames are evicted last only within KeptShare of the current budget; the excess (LRU first) goes right after unwanted frames
        // (sorted first: score 1e9+, key frames a quarter of it) and before any wanted one. So a budget that shrank after tabs were
        // deactivated (other apps took memory) never starves the active tab, and no playhead frame goes while a dead frame stays. Within the
        // share, a reactivated tab still finds its frame.
        if (kept is not null)
        {
            kept.Sort(static (a, b) => b.Score.CompareTo(a.Score));
            var (over, first) = (_keptBytes - KeptShare(_budget), 0);
            for (; first < kept.Count && over > 0; first++)
                over -= kept[first].Frame.Bytes;
            scored.InsertRange(unwanted, kept.Take(first));
            scored.AddRange(kept.Skip(first));
        }

        // Thrash: evictees were just decoded or sit near a shown or sought time, so the project needs more than the budget. Grow a step
        // when allowed; then evict only what exceeds the grown budget.
        if (mayGrow && WouldThrash(scored, _budget * 9 / 10) && TryGrowLocked(_clock()) && _bytes <= _budget)
            return;

        var target = _budget * 9 / 10;
        foreach (var (_, frame, list, _) in scored)
        {
            if (_bytes <= target)
                break;
            list.Remove(frame);
            _bytes -= frame.Bytes;
            Evictions++;
            Unmark(frame);
            FreeLocked(frame);
        }

        foreach (var source in _bySource.Where(p => p.Value.Count == 0).Select(p => p.Key).ToList())
            _bySource.Remove(source);
    }

    /// <summary>True when any frame evicted to reach <paramref name="target"/> is still needed (MemoryTier.IsThrash).</summary>
    private bool WouldThrash(List<(double Score, CachedFrame Frame, List<CachedFrame> List, double Near)> scored, long target)
    {
        var now = _clock();
        var left = _bytes;
        foreach (var (_, frame, _, near) in scored)
        {
            if (left <= target)
                break;
            left -= frame.Bytes;
            if (MemoryTier.IsThrash((now - frame.Inserted) / (double)System.Diagnostics.Stopwatch.Frequency, near))
                return true;
        }

        return false;
    }

    /// <summary>Removes a frame from accounting; it is freed (or reused) once no render pins it.</summary>
    private void Retire(CachedFrame frame)
    {
        _bytes -= frame.Bytes;
        Unmark(frame);
        if (frame.Pins > 0)
        {
            // Still pinned: release later (renderer unpins; the next collection or trim disposes orphans).
            _orphans.Add(frame);
            return;
        }

        FreeLocked(frame);
    }

    private readonly List<CachedFrame> _orphans = [];

    /// <summary>Recycles frames retired while drawn once their render unpinned them (called after each frame).</summary>
    public void CollectOrphans()
    {
        lock (_gate)
        {
            SweepDyingLocked();
            for (var i = _orphans.Count - 1; i >= 0; i--)
            {
                if (_orphans[i].Pins == 0)
                {
                    FreeLocked(_orphans[i]);
                    _orphans.RemoveAt(i);
                }
            }
        }
    }

    private void FreeLocked(CachedFrame frame)
    {
        frame.Retired = GpuStamp.Now(_gpu12);
        if (_freeBytes + frame.Bytes > MemoryTier.FreeListCap(_budget) || _free.Count >= 64)
        {
            Bury(frame);
            return;
        }

        _free.Add(frame);
        _freeBytes += frame.Bytes;
    }

    // Frames out of the cache whose texture a submitted command list may still read: freed by SweepDying once every queue passed them.
    private readonly List<CachedFrame> _dying = [];

    private void Bury(CachedFrame frame)
    {
        if (Settled(frame))
            frame.Dispose();
        else
            _dying.Add(frame);
    }

    private void SweepDying()
    {
        lock (_gate)
            SweepDyingLocked();
    }

    private void SweepDyingLocked()
    {
        for (var i = _dying.Count - 1; i >= 0; i--)
        {
            if (Settled(_dying[i]))
            {
                _dying[i].Dispose();
                _dying.RemoveAt(i);
            }
        }
    }

    // ----- Slot pressure (Pass 6.0A4, A2) -----

    /// <summary>Frames evicted for bindless slots rather than bytes (goldens, telemetry).</summary>
    internal int SlotEvictions;

    /// <summary>
    /// The persistent bindless range as the cache's second budget (two slots per frame; Dx12Bindless.PersistentHeadroom left to everything
    /// else): frees the free list, then evicts the least recently used unpinned frames (background-tab kept frames last) until
    /// <paramref name="wanted"/> slots are free, then waits (bounded) for the graphics queue when evictees are still read. Returns the slots
    /// freed. Dx12DescriptorHeaps.RelievePersistent calls it outside the heap's lock, so a full range evicts instead of failing a lane.
    /// </summary>
    internal int RelieveSlots(uint wanted)
    {
        if (_gpu12 is not { } gpu)
            return 0;
        // F4 (Pass 6.0A4): hysteresis. A request at the headroom frees a batch above it, so the next decodes allocate without a rescan.
        if (wanted >= Dx12Bindless.PersistentHeadroom && wanted < Dx12Bindless.PersistentHeadroom + Dx12Bindless.ReliefBatch)
            wanted = Dx12Bindless.PersistentHeadroom + Dx12Bindless.ReliefBatch;
        var heaps = gpu.Descriptors;
        var before = heaps.PersistentFree;
        lock (_gate)
        {
            SweepDyingLocked();
            while (_free.Count > 0 && heaps.PersistentFree < wanted)
            {
                var free = _free[^1];
                _free.RemoveAt(_free.Count - 1);
                _freeBytes -= free.Bytes;
                Bury(free);
            }

            var need = (int)wanted - heaps.PersistentFree;
            if (need > 0)
            {
                var victims = new List<(CachedFrame Frame, List<CachedFrame> List)>();
                foreach (var list in _bySource.Values)
                {
                    foreach (var frame in list)
                    {
                        if (frame.Pins == 0)
                            victims.Add((frame, list));
                    }
                }

                victims.Sort(static (a, b) => a.Frame.Kept != b.Frame.Kept ? a.Frame.Kept.CompareTo(b.Frame.Kept) : a.Frame.LastUsed.CompareTo(b.Frame.LastUsed));
                foreach (var (frame, list) in victims)
                {
                    if (need <= 0)
                        break;
                    list.Remove(frame);
                    _bytes -= frame.Bytes;
                    Evictions++;
                    SlotEvictions++;
                    Unmark(frame);
                    frame.Retired = GpuStamp.Now(gpu);
                    Bury(frame);
                    need -= 2;
                }

                foreach (var source in _bySource.Where(p => p.Value.Count == 0).Select(p => p.Key).ToList())
                    _bySource.Remove(source);
            }
        }

        // Evictees a submitted list still reads free their slots once the graphics queue passes it (bounded: a pressure path, not a frame's).
        if (heaps.PersistentFree < wanted && DyingCount > 0)
        {
            _ = gpu.Graphics.Fence.Wait(gpu.Graphics.Fence.LastSignaled, 100);
            SweepDying();
        }

        return Math.Max(0, heaps.PersistentFree - before);
    }

    /// <summary>Frames waiting for the GPU before their texture is freed (goldens).</summary>
    internal int DyingCount
    {
        get
        {
            lock (_gate)
                return _dying.Count;
        }
    }

    // ----- Residency (ID3D12Device1::SetResidencyPriority) -----

    private readonly List<nint> _toHigh = [], _toNormal = [], _toLow = [];

    /// <summary>Cached frames now at HIGH and at LOW residency priority (the rest NORMAL); published for goldens and the memory readout.</summary>
    public int ResidentHigh { get; private set; }

    public int ResidentLow { get; private set; }

    /// <summary>
    /// Re-ranks cached frames' VRAM residency around the times of interest (MemoryTier.ResidencyFor): the active playhead's neighbourhood
    /// (and pinned or kept frames) HIGH, the nearby scrub range NORMAL, distant frames LOW, so under memory pressure Windows pages out the
    /// distant scrub tiles first. Only frames whose rank changed are passed to the driver, in batches of 256; runs with the DXGI budget poll.
    /// </summary>
    public void UpdateResidency()
    {
        if (_gpu12 is not { Device1Pointer: not 0 } gpu)
            return;
        lock (_gate)
        {
            _toHigh.Clear();
            _toNormal.Clear();
            _toLow.Clear();
            int high = 0, low = 0;
            foreach (var (source, list) in _bySource)
            {
                foreach (var frame in list)
                {
                    var nearest = double.PositiveInfinity;
                    foreach (var interest in _interests)
                    {
                        if (interest.Source == source)
                            nearest = Math.Min(nearest, Math.Abs(interest.Seconds - frame.Time));
                    }

                    var want = MemoryTier.ResidencyFor(nearest, frame.Pins > 0 || frame.Kept, _unified);
                    high += want == D3D12.ResidencyHigh ? 1 : 0;
                    low += want == D3D12.ResidencyLow ? 1 : 0;
                    if (want == frame.Residency || frame.Planar is not { Resource: not 0 } texture)
                        continue;
                    frame.Residency = want;
                    (want == D3D12.ResidencyHigh ? _toHigh : want == D3D12.ResidencyLow ? _toLow : _toNormal).Add(texture.Resource);
                }
            }

            (ResidentHigh, ResidentLow) = (high, low);

            // Inside the lock: no frame is freed while the driver reads its pointer.
            SetResidency(gpu, _toHigh, D3D12.ResidencyHigh);
            SetResidency(gpu, _toNormal, D3D12.ResidencyNormal);
            SetResidency(gpu, _toLow, D3D12.ResidencyLow);
        }
    }

    private static void SetResidency(Dx12Device gpu, List<nint> resources, uint priority)
    {
        var all = CollectionsMarshal.AsSpan(resources);
        for (var at = 0; at < all.Length; at += 256)
            _ = gpu.SetResidency(all.Slice(at, Math.Min(256, all.Length - at)), priority);
    }

    // ----- DXGI (Direct3D 12 adapter, no D3D11) -----

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoMemoryInfo
    {
        public ulong Budget, CurrentUsage, AvailableForReservation, CurrentReservation;
    }

    private static nint Adapter3Of(long luid)
    {
        if (luid == 0)
            return 0;
        var factory = Dxgi12.CreateFactory();
        if (factory == 0)
            return 0;
        var adapter = Dxgi12.AdapterByLuid(factory, luid);
        try
        {
            return adapter == 0 ? 0 : Com.Query(adapter, Iid.DxgiAdapter3);
        }
        finally
        {
            Com.Release(ref adapter);
            Com.Release(ref factory);
        }
    }

    // IDXGIAdapter3::QueryVideoMemoryInfo for the local segment group (VRAM; all memory on unified-memory GPUs).
    private static bool QueryLocalMemory(nint adapter3, out VideoMemoryInfo info)
    {
        VideoMemoryInfo result;
        var ok = ((delegate* unmanaged<nint, uint, uint, VideoMemoryInfo*, int>)Com.Table(adapter3)[IDXGIAdapter3Slot.QueryVideoMemoryInfo])(adapter3, 0, 0, &result) >= 0;
        info = ok ? result : default;
        return ok;
    }

    private static int IndexAtOrBefore(List<CachedFrame> list, double seconds)
    {
        int low = 0, high = list.Count - 1, found = -1;
        while (low <= high)
        {
            var mid = (low + high) >> 1;
            if (list[mid].Time <= seconds)
                (found, low) = (mid, mid + 1);
            else
                high = mid - 1;
        }

        return found;
    }

    private static int IndexAtOrAfter(List<CachedFrame> list, double seconds)
    {
        int low = 0, high = list.Count;
        while (low < high)
        {
            var mid = (low + high) >> 1;
            if (list[mid].Time < seconds)
                low = mid + 1;
            else
                high = mid;
        }

        return low;
    }

    public void Dispose()
    {
        // Textures go only once no queue reads them; a live device that does not go idle keeps them (never freed under the GPU).
        if (_gpu12 is { } gpu && !gpu.WaitIdle(2000) && gpu.CaptureRemoval() >= 0)
        {
            Services.GpuNativeBreadcrumbs.Mark("D3D12", "the frame cache was disposed with its device busy: its textures are kept");
            Com.Release(ref _adapter3);
            return;
        }

        lock (_gate)
        {
            // W1 F7: WaitIdle covers the device's queues only; a frame a decoder's private uploader still copies into is kept (one bounded
            // wait for all, then never freed under the copy).
            var deadline = Environment.TickCount64 + 2000;
            var kept = 0;
            void Free(CachedFrame frame)
            {
                if (frame.WaitLanded((int)Math.Max(0, deadline - Environment.TickCount64)))
                    frame.Dispose();
                else
                    kept++;
            }

            foreach (var frame in _dying)
                Free(frame);
            _dying.Clear();
            foreach (var list in _bySource.Values)
            {
                foreach (var frame in list)
                    Free(frame);
            }

            _bySource.Clear();
            foreach (var frame in _free)
                Free(frame);
            _free.Clear();
            foreach (var frame in _orphans)
                Free(frame);
            _orphans.Clear();
            if (kept > 0)
                Services.GpuNativeBreadcrumbs.Mark("D3D12", $"the frame cache was disposed with {kept} native copies pending: their textures are kept");
            (_bytes, _freeBytes, _keptBytes) = (0, 0, 0);

            // Pass 6.0B2: the CrossAdapter intake's copy queue goes only once no adopted frame's copy may still run on it.
            if (kept == 0)
                DisposeCrossAdapter();
        }

        Com.Release(ref _adapter3);
    }
}

/// <summary>System commit (RAM + page file) and physical memory queries.</summary>
internal static partial class SystemCommit
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);

    /// <summary>Remaining commit, commit limit and available physical RAM (AvailPhys), bytes; false when unavailable.</summary>
    public static bool TryRead(out long left, out long limit, out long availablePhysical)
    {
        var status = new MemoryStatus { Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MemoryStatus>() };
        var read = GlobalMemoryStatusEx(ref status) && status.TotalPageFile > 0;
        (left, limit, availablePhysical) = read ? ((long)status.AvailablePageFile, (long)status.TotalPageFile, (long)status.AvailablePhysical) : (0, 0, 0);
        return read;
    }

    /// <summary>Total physical RAM in bytes; 0 when unavailable.</summary>
    public static long PhysicalMemory()
    {
        var status = new MemoryStatus { Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status) ? (long)status.TotalPhysical : 0;
    }
}
