using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor.Dx12;

/// <summary>
/// A frame's intermediate texture (RGBA16F working targets, blur ping-pong, SPD mips' scratch, effect passes), placed in the transient heap
/// and aliased with others whose lifetimes do not overlap. Its contents are undefined from <see cref="Dx12TransientHeap.Rent"/> until the
/// pass that activates it (<see cref="Dx12TransientHeap.Activate"/>) writes it whole.
/// </summary>
internal sealed class Dx12TransientTexture
{
    internal Dx12TransientTexture(nint resource, ResourceDesc desc, ulong offset, ulong size, bool committed)
    {
        Resource = resource;
        Desc = desc;
        Offset = offset;
        Size = size;
        IsCommitted = committed;
    }

    public nint Resource { get; internal set; }

    public ResourceDesc Desc { get; }

    public int Width => (int)Desc.Width;

    public int Height => (int)Desc.Height;

    public uint Format => Desc.Format;

    /// <summary>Where it sits in the heap, and the bytes it takes there.</summary>
    public ulong Offset { get; }

    public ulong Size { get; }

    /// <summary>A committed texture of its own (the heap was full this frame; the next frame's heap is larger).</summary>
    public bool IsCommitted { get; }

    /// <summary>Its persistent bindless SRV slot, UAV slot, and its RTV.</summary>
    public uint Srv { get; internal set; }

    public uint Uav { get; internal set; }

    public CpuDescriptor Rtv { get; internal set; }

    /// <summary>Its usage as the last pass left it (callers update it with <see cref="Dx12TransientHeap.Use"/>).</summary>
    public Dx12Usage Usage { get; internal set; } = Dx12Usage.Undefined;

    internal long LastFrame;
    internal bool Rented;
    internal bool Returned;
    internal bool ReusedInFrame;

    /// <summary>Estimated footprint bytes even when committed (for aliasing savings &amp; growth accounting; <see cref="Size"/> stays 0 for committed).</summary>
    internal ulong FootprintBytes;

    /// <summary>
    /// The sync scope of its last use once a later texture sharing its memory finished it this frame (0 before): every later texture placed
    /// over it waits for that scope, not only the first (enhanced barriers; Pass 6.0A3 L2).
    /// </summary>
    internal uint FinishedSync;

    /// <summary>How many of its views it holds, in the order Describe acquires them: 1 the SRV slot, 2 also the UAV slot, 3 also the RTV.</summary>
    internal int ViewsHeld;
}

/// <summary>Per-frame VRAM aliasing telemetry for <see cref="Dx12TransientHeap"/>.</summary>
internal readonly record struct Dx12TransientAliasingStats(
    ulong FrameRequestedBytes,
    ulong FramePeakLiveBytes,
    ulong HeapCapacityBytes,
    int AliasedReuses,
    int FrameRentals)
{
    /// <summary>Bytes saved this frame compared to non-aliased dedicated allocations.</summary>
    public ulong SavedBytes => FrameRequestedBytes > FramePeakLiveBytes ? FrameRequestedBytes - FramePeakLiveBytes : 0;

    /// <summary>Fraction of transient VRAM saved by aliasing (0.0 to 1.0; typically 0.40-0.65 on multi-layer/Kawase frames).</summary>
    public double SavingsRatio => FrameRequestedBytes == 0 ? 0.0 : (double)SavedBytes / FrameRequestedBytes;
}

/// <summary>
/// A bucketed transient texture (<see cref="Dx12TransientHeap.RentBucket"/>) plus the active top-left pixel region
/// (mirrors <see cref="GpuTextureRegion"/> so <c>SceneRenderer</c> can swap pooled layer targets to aliased transient
/// targets with matching <see cref="Uv"/> coordinates).
/// </summary>
internal readonly record struct Dx12TransientRegion(Dx12TransientTexture Texture, int Width, int Height)
{
    public System.Numerics.Vector4 Uv => new(0, 0, (float)Width / Math.Max(Texture.Width, 1), (float)Height / Math.Max(Texture.Height, 1));
}

/// <summary>
/// Zero-allocation scoped lease for a <see cref="Dx12TransientTexture"/>: returns the texture to its heap with its
/// last tracked <see cref="Dx12Usage"/> so its heap interval is immediately available for downstream aliasing.
/// </summary>
internal struct Dx12TransientLease
{
    private Dx12TransientHeap? _heap;
    private Dx12TransientTexture? _texture;

    internal Dx12TransientLease(Dx12TransientHeap heap, Dx12TransientTexture texture) =>
        (_heap, _texture) = (heap, texture);

    public readonly Dx12TransientTexture Texture => _texture ?? throw new InvalidOperationException("Transient lease has been released.");

    public readonly bool IsActive => _texture is not null;

    public readonly void Use(Dx12CommandList list, Dx12Usage usage) => Dx12TransientHeap.Use(list, Texture, usage);

    public void Release()
    {
        if (_heap is { } heap && _texture is { } texture)
        {
            _texture = null;
            _heap = null;
            heap.Return(texture, texture.Usage);
        }
    }
}

/// <summary>
/// Effect-pass ping-pong helper over <see cref="Dx12TransientHeap"/>: keeps at most two targets live during a chain of
/// layer/effect passes and returns each consumed input immediately so subsequent passes or Kawase blurs alias over it.
/// Ready for <c>SceneRenderer</c> Zones 1-3 wiring.
/// </summary>
internal struct Dx12TransientPingPong
{
    private readonly Dx12TransientHeap _heap;
    private readonly int _width;
    private readonly int _height;
    private readonly uint _format;
    private readonly bool _bucketed;
    private Dx12TransientTexture? _current;
    private Dx12TransientTexture? _pendingNext;
    private int _steps;

    internal Dx12TransientPingPong(Dx12TransientHeap heap, int width, int height, uint format, bool bucketed)
    {
        (_heap, _width, _height, _format, _bucketed) = (heap, width, height, format, bucketed);
        _current = null;
        _pendingNext = null;
        _steps = 0;
    }

    public readonly Dx12TransientTexture? Current => _current;

    public readonly int Width => _width;

    public readonly int Height => _height;

    public readonly System.Numerics.Vector4 Uv => _current is null
        ? new(0, 0, 1, 1)
        : new(0, 0, (float)_width / Math.Max(_current.Width, 1), (float)_height / Math.Max(_current.Height, 1));

    public readonly int StepsCompleted => _steps;

    /// <summary>Rents and activates the initial target for Zone 0 / first pass.</summary>
    public Dx12TransientTexture Begin(Dx12CommandList list, Dx12Usage initialWriteUsage = Dx12Usage.RenderTarget)
    {
        if (_current is not null)
            throw new InvalidOperationException("Ping-pong chain has already begun.");
        _current = RentTarget();
        _heap.Activate(list, _current, initialWriteUsage);
        return _current;
    }

    /// <summary>
    /// Prepares the next effect pass: transitions <see cref="Current"/> to <see cref="Dx12Usage.ShaderResource"/> and
    /// rents + activates a fresh output target (aliasing any previously returned transient memory).
    /// </summary>
    public (Dx12TransientTexture Input, Dx12TransientTexture Output) BeginStep(Dx12CommandList list, Dx12Usage outputWriteUsage = Dx12Usage.RenderTarget)
    {
        if (_current is null)
            throw new InvalidOperationException("Call Begin before BeginStep.");
        if (_pendingNext is not null)
            throw new InvalidOperationException("CommitStep must be called before starting another step.");

        Dx12TransientHeap.Use(list, _current, Dx12Usage.ShaderResource);
        var next = RentTarget();
        _heap.Activate(list, next, outputWriteUsage);
        _pendingNext = next;
        return (_current, next);
    }

    /// <summary>
    /// Commits the step recorded after <see cref="BeginStep"/>: returns the old input texture immediately to the
    /// transient heap (making its memory free for aliasing by the next step or sub-pass) and promotes Output to Current.
    /// </summary>
    public Dx12TransientTexture CommitStep()
    {
        if (_pendingNext is null || _current is null)
            throw new InvalidOperationException("No active step to commit.");

        var previous = _current;
        _current = _pendingNext;
        _pendingNext = null;
        _steps++;
        _heap.Return(previous, previous.Usage);
        return _current;
    }

    /// <summary>Returns the final texture to the caller (detaching it from the helper) and drops any uncommitted scratch.</summary>
    public Dx12TransientTexture TakeResult(Dx12CommandList list, Dx12Usage readUsage = Dx12Usage.ShaderResource)
    {
        if (_pendingNext is not null)
        {
            _heap.Return(_pendingNext, _pendingNext.Usage);
            _pendingNext = null;
        }

        if (_current is null)
            throw new InvalidOperationException("Ping-pong chain has no current target.");
        var result = _current;
        _current = null;
        Dx12TransientHeap.Use(list, result, readUsage);
        return result;
    }

    /// <summary>Returns all targets currently held by this helper to the transient heap (abort/cleanup).</summary>
    public void ReleaseAll()
    {
        if (_pendingNext is not null)
        {
            _heap.Return(_pendingNext, _pendingNext.Usage);
            _pendingNext = null;
        }

        if (_current is not null)
        {
            _heap.Return(_current, _current.Usage);
            _current = null;
        }
    }

    private readonly Dx12TransientTexture RentTarget() => _bucketed
        ? _heap.Rent(TexturePool.BucketSize(_width), TexturePool.BucketSize(_height), _format)
        : _heap.Rent(_width, _height, _format);
}

/// <summary>
/// Dual-Kawase blur pyramid helper over <see cref="Dx12TransientHeap"/>: allocates progressively halved levels on
/// downsample and returns each coarser level immediately after upsampling consumes it, allowing downstream effects and
/// layers to alias the pyramid's memory within the same frame. Ready for <c>SceneRenderer.Fx.cs</c> Kawase wiring.
/// </summary>
internal sealed class Dx12TransientKawasePyramid
{
    public const int MaxLevels = 6;

    private readonly Dx12TransientHeap _heap;
    private readonly Dx12TransientTexture?[] _levels = new Dx12TransientTexture?[MaxLevels];
    private readonly (int Width, int Height)[] _sizes = new (int, int)[MaxLevels];
    private uint _format = Dxgi12Format.R16G16B16A16Float;

    public Dx12TransientKawasePyramid(Dx12TransientHeap heap) => _heap = heap;

    public int LevelCount { get; private set; }

    public int KeepLevel { get; private set; }

    public float Offset { get; private set; }

    public (int Width, int Height) SizeOf(int level) => _sizes[level];

    public Dx12TransientTexture? Level(int level) => level >= 0 && level < LevelCount ? _levels[level] : null;

    /// <summary>Plans a Dual-Kawase pyramid for <paramref name="sourceWidth"/> x <paramref name="sourceHeight"/> and <paramref name="reach"/>.</summary>
    public void Plan(int sourceWidth, int sourceHeight, float reach, int keep = 0, uint format = Dxgi12Format.R16G16B16A16Float)
    {
        ReleaseUnused();
        var (levels, offset) = SceneRenderer.KawaseShape(reach, sourceWidth, sourceHeight);
        LevelCount = levels;
        KeepLevel = Math.Clamp(keep, 0, levels - 1);
        Offset = offset;
        _format = format;

        var (w, h) = (sourceWidth, sourceHeight);
        for (var i = 0; i < levels; i++)
        {
            w = SceneRenderer.KawaseSide(w);
            h = SceneRenderer.KawaseSide(h);
            _sizes[i] = (w, h);
        }
    }

    /// <summary>Rents and activates downsample level <paramref name="level"/> (0 = half source).</summary>
    public Dx12TransientTexture AcquireDownLevel(Dx12CommandList list, int level, Dx12Usage writeUsage = Dx12Usage.RenderTarget)
    {
        if (level < 0 || level >= LevelCount)
            throw new ArgumentOutOfRangeException(nameof(level));
        var (w, h) = _sizes[level];
        var tex = _heap.Rent(w, h, _format);
        _heap.Activate(list, tex, writeUsage);
        _levels[level] = tex;
        return tex;
    }

    /// <summary>Transitions downsample level <paramref name="level"/> to shader-readable so the next level can sample it.</summary>
    public void FinishDownLevel(Dx12CommandList list, int level)
    {
        if (_levels[level] is { } tex)
            Dx12TransientHeap.Use(list, tex, Dx12Usage.ShaderResource);
    }

    /// <summary>
    /// Prepares an upsample pass from <paramref name="fromLevel"/> into <c>fromLevel - 1</c> (ensuring source is
    /// <see cref="Dx12Usage.ShaderResource"/> and destination is <paramref name="writeUsage"/>).
    /// </summary>
    public (Dx12TransientTexture From, Dx12TransientTexture Into) PrepareUpStep(Dx12CommandList list, int fromLevel, Dx12Usage writeUsage = Dx12Usage.RenderTarget)
    {
        if (fromLevel <= 0 || fromLevel >= LevelCount)
            throw new ArgumentOutOfRangeException(nameof(fromLevel));
        var from = _levels[fromLevel] ?? throw new InvalidOperationException($"Level {fromLevel} was not acquired.");
        var into = _levels[fromLevel - 1] ?? throw new InvalidOperationException($"Level {fromLevel - 1} was not acquired.");
        Dx12TransientHeap.Use(list, from, Dx12Usage.ShaderResource);
        Dx12TransientHeap.Use(list, into, writeUsage);
        return (from, into);
    }

    /// <summary>
    /// Finishes the upsample step from <paramref name="fromLevel"/>: immediately returns <paramref name="fromLevel"/>
    /// to the transient heap so its memory can alias right away, and transitions <c>fromLevel - 1</c> to readable.
    /// </summary>
    public void FinishUpStep(Dx12CommandList list, int fromLevel)
    {
        if (_levels[fromLevel] is { } from)
        {
            _heap.Return(from, from.Usage);
            _levels[fromLevel] = null;
        }

        if (fromLevel > 0 && _levels[fromLevel - 1] is { } into)
            Dx12TransientHeap.Use(list, into, Dx12Usage.ShaderResource);
    }

    /// <summary>Returns any unused levels below <see cref="KeepLevel"/> and hands back the final blurred level.</summary>
    public Dx12TransientTexture TakeResult(Dx12CommandList list, Dx12Usage readUsage = Dx12Usage.ShaderResource)
    {
        var result = _levels[KeepLevel] ?? throw new InvalidOperationException("KeepLevel was not acquired.");
        _levels[KeepLevel] = null;
        ReleaseUnused();
        Dx12TransientHeap.Use(list, result, readUsage);
        return result;
    }

    /// <summary>Returns all levels still held by this pyramid back to the transient heap.</summary>
    public void ReleaseUnused()
    {
        for (var i = 0; i < _levels.Length; i++)
        {
            if (_levels[i] is { } tex)
            {
                _heap.Return(tex, tex.Usage);
                _levels[i] = null;
            }
        }
    }
}

/// <summary>
/// Placed-resource transient heap aliasing: one ID3D12Heap of scratch VRAM per device; each frame's intermediates are placed in it first
/// fit, and memory a pass has finished with (<see cref="Return"/>) is placed again for a later pass of the same frame, behind an aliasing
/// barrier (<see cref="Activate"/>), which cuts the 4K FP16 intermediates' VRAM by half or more. Placed resources are kept across frames
/// (one per offset and description) so a steady frame makes none; unused ones go after 240 frames. A frame that does not fit gets committed
/// textures and the next frame's heap grows to fit. Graphics-queue intermediates only (one recording thread).
/// </summary>
internal sealed unsafe class Dx12TransientHeap : IDisposable
{
    private const long ExpiryFrames = 240;
    private const ulong Alignment = D3D12.PlacementAlignment;

    private readonly Dx12Device _gpu;
    private nint _heap;
    private readonly List<(ulong Offset, ulong Size)> _free = [];
    private readonly List<Dx12TransientTexture> _placed = [];
    private readonly List<Dx12TransientTexture> _returned = [];
    private readonly List<(Dx12TransientTexture Texture, long Frame)> _committed = [];
    private long _frame;
    private ulong _used, _highWater;
    private ulong _frameRequestedBytes, _framePeakLiveBytes;
    private int _frameAliasedReuses, _frameRentals;
    private bool _overflowed, _touched;

    public Dx12TransientHeap(Dx12Device gpu, ulong capacity)
    {
        _gpu = gpu;
        Capacity = Round(capacity);
    }

    /// <summary>The heap's size in bytes (0 until the first frame makes it).</summary>
    public ulong Capacity { get; private set; }

    /// <summary>The most concurrent bytes one frame has had live at once since the heap was made.</summary>
    public ulong HighWater => _highWater;

    /// <summary>Current bytes of simultaneously rented (unreturned) textures in this frame.</summary>
    public ulong LiveBytes => _used;

    /// <summary>Committed textures handed out because a frame did not fit (each grows the next frame's heap).</summary>
    public int Overflows { get; private set; }

    /// <summary>Placed resources kept for reuse.</summary>
    public int PlacedCount => _placed.Count;

    /// <summary>Committed overflow textures still held (released once no frame in flight can read them).</summary>
    internal int CommittedCount => _committed.Count;

    /// <summary>Aliasing savings snapshot for the current frame (non-aliased baseline vs peak live VRAM).</summary>
    public Dx12TransientAliasingStats FrameStats => new(_frameRequestedBytes, _framePeakLiveBytes, Capacity, _frameAliasedReuses, _frameRentals);

    /// <summary>
    /// Recommended initial/trim transient heap budget by VRAM tier: 32 MB on 4 GB / small / unified-memory cards
    /// (cutting transient VRAM 40-60% via layer/effect/Kawase aliasing), 64 MB on 6-8 GB cards, 96 MB on 12+ GB cards.
    /// </summary>
    public static ulong RecommendedBudgetBytes(long dedicatedVideoMemory, bool unifiedMemory) =>
        unifiedMemory || dedicatedVideoMemory <= 4L << 30 ? 32UL << 20
        : dedicatedVideoMemory >= 12L << 30 ? 96UL << 20
        : 64UL << 20;

    /// <summary>Creates a bucketed transient texture region matching <see cref="GpuTextureRegion"/> semantics.</summary>
    public Dx12TransientRegion RentBucket(int width, int height, uint format = Dxgi12Format.R16G16B16A16Float)
    {
        width = Math.Clamp(width, 1, D3D12.MaxTexture2D);
        height = Math.Clamp(height, 1, D3D12.MaxTexture2D);
        return new Dx12TransientRegion(Rent(TexturePool.BucketSize(width), TexturePool.BucketSize(height), format), width, height);
    }

    /// <summary>Rents a transient texture and immediately records its aliasing/discard activation barrier.</summary>
    public Dx12TransientTexture RentAndActivate(Dx12CommandList list, int width, int height, Dx12Usage initialUsage, uint format = Dxgi12Format.R16G16B16A16Float)
    {
        var texture = Rent(width, height, format);
        Activate(list, texture, initialUsage);
        return texture;
    }

    /// <summary>Rents and activates a zero-allocation scoped lease (<see cref="Dx12TransientLease"/>).</summary>
    public Dx12TransientLease RentScoped(Dx12CommandList list, int width, int height, Dx12Usage initialUsage, uint format = Dxgi12Format.R16G16B16A16Float) =>
        new(this, RentAndActivate(list, width, height, initialUsage, format));

    /// <summary>Creates a ping-pong effect chain helper backed by this transient heap (ready for <c>SceneRenderer</c> Zones 1-3).</summary>
    public Dx12TransientPingPong CreatePingPong(int width, int height, uint format = Dxgi12Format.R16G16B16A16Float, bool bucketed = true) =>
        new(this, Math.Clamp(width, 1, D3D12.MaxTexture2D), Math.Clamp(height, 1, D3D12.MaxTexture2D), format, bucketed);

    /// <summary>
    /// Shrinks an oversized heap back to <paramref name="targetBytes"/> between frames (when nothing is rented),
    /// retiring the old heap behind the graphics fence via <see cref="GpuFrame.Retire"/> with zero CPU stall.
    /// </summary>
    public bool TrimToBudget(ulong targetBytes)
    {
        var wanted = Round(Math.Max(targetBytes, 4UL << 20));
        if (_heap == 0 || Capacity <= wanted || _used > 0)
            return false;

        foreach (var texture in _placed)
            Retire(texture);
        _placed.Clear();
        _returned.Clear();
        _free.Clear();
        GpuFrame.Retire(_gpu, new RetiredHeap(_heap));
        _heap = 0;
        Capacity = wanted;
        _highWater = Math.Min(_highWater, wanted);
        _overflowed = false;
        return true;
    }

    /// <summary>Bytes of the heap free for placing in this frame (the whole <see cref="Capacity"/> right after <see cref="BeginFrame"/>).</summary>
    internal ulong FreeBytes
    {
        get
        {
            ulong bytes = 0;
            foreach (var (_, size) in _free)
                bytes += size;
            return bytes;
        }
    }

    /// <summary>
    /// Test seam (the injected Describe fault): called with the texture as it stands at each step of Describe (0 before any view, then
    /// after the SRV, the UAV and the RTV are made); a throw fails that Rent, which gives back every view, the resource and the heap
    /// interval it took. Null in the app.
    /// </summary>
    internal Action<Dx12TransientTexture, int>? DescribeFault { get; set; }

    /// <summary>
    /// Ensures the transient heap has been initialized for the current frame before the first <see cref="Rent"/>
    /// (zero-cost once a heap exists; avoids Frame-1 or post-trim committed overflows while keeping unused devices lazy).
    /// </summary>
    public void BeginFrameIfNeeded()
    {
        if (_heap == 0)
            BeginFrame();
    }

    /// <summary>
    /// A11 (Pass 6.0A4): ends a frame that rented from the heap (SceneRenderer calls it once per frame, beside TexturePool.EndFrame): its
    /// intermediates are free for the next frame and overflow textures retire (they were kept for ever before: nothing began a frame). A
    /// frame that rented nothing changes nothing, so a device that never blurs never makes the heap (Law 2).
    /// </summary>
    public void EndFrameIfUsed()
    {
        if (!_touched)
            return;
        _touched = false;
        BeginFrame();
    }

    /// <summary>Starts a frame: every texture of the last frame is free again; the heap grows first if the last frame did not fit.</summary>
    public void BeginFrame()
    {
        _frame++;
        if (_overflowed || _heap == 0)
            Grow();
        _free.Clear();
        _free.Add((0, Capacity));
        _returned.Clear();
        _used = 0;
        _frameRequestedBytes = 0;
        _framePeakLiveBytes = 0;
        _frameAliasedReuses = 0;
        _frameRentals = 0;
        for (var i = _placed.Count - 1; i >= 0; i--)
        {
            var texture = _placed[i];
            texture.Rented = texture.Returned = texture.ReusedInFrame = false;
            if (_frame - texture.LastFrame > ExpiryFrames)
            {
                Retire(texture);
                _placed.RemoveAt(i);
            }
        }

        for (var i = _committed.Count - 1; i >= 0; i--)
        {
            if (_frame - _committed[i].Frame > Dx12CommandList.FramesInFlight)
            {
                Retire(_committed[i].Texture);
                _committed.RemoveAt(i);
            }
        }
    }

    // F9 (Pass 6.0A4): BeginFrame runs at the end of a frame whose list is not submitted yet (EndFrameIfUsed), so nothing it drops is released
    // here: its views and resource go once the graphics queue passes the list that used it last (the open list's submission, else everything
    // submitted; GpuFrame.Retire), never under unsubmitted or running work.
    private void Retire(Dx12TransientTexture texture) => GpuFrame.Retire(_gpu, new RetiredTexture(this, texture));

    private sealed class RetiredTexture(Dx12TransientHeap owner, Dx12TransientTexture texture) : IDisposable
    {
        public void Dispose() => owner.Release(texture);
    }

    // An outgrown heap: released with the same fence as the placed resources it holds.
    private sealed class RetiredHeap(nint heap) : IDisposable
    {
        private nint _heap = heap;

        public void Dispose() => Com.Release(ref _heap);
    }

    /// <summary>
    /// A texture for this frame, RT- and UAV-capable (a format both allow: RGBA16F, RGBA8, R16F, RG16F, R32F, R8, R16...). Its contents are
    /// undefined: <see cref="Activate"/> it in the first pass that writes it.
    /// </summary>
    public Dx12TransientTexture Rent(int width, int height, uint format = Dxgi12Format.R16G16B16A16Float)
    {
        _touched = true;
        var desc = D3D12.Texture2D(width, height, format, D3D12.ResourceFlagAllowRenderTarget | D3D12.ResourceFlagAllowUnorderedAccess);

        // A kept placed resource of this description whose memory is free now (unused this frame, or returned earlier this frame): reused as it is.
        foreach (var kept in _placed)
        {
            if ((!kept.Rented || kept.Returned) && Same(kept.Desc, desc) && Take(kept.Offset, kept.Size))
                return Hand(kept);
        }

        // Perf sweep (6.0): the driver sizes the description only when nothing kept is reused (the steady path never needs it).
        var size = Round(_gpu.Device.GetResourceAllocationInfo(desc).SizeInBytes);
        var offset = FirstFit(size);
        if (offset == ulong.MaxValue)
        {
            // The frame did not fit (the next one grows the heap) even when the committed texture then fails; it counts once handed out.
            _overflowed = true;
            var overflow = Committed(desc, size);
            Overflows++;
            return overflow;
        }

        var texture = Place(desc, offset, size);
        _placed.Add(texture);
        return Hand(texture);
    }

    /// <summary>
    /// The pass that last used <paramref name="texture"/> is recorded: its memory may be placed again for a later pass of this frame.
    /// <paramref name="lastUsage"/> is how that pass left it (the aliasing barrier finishes it).
    /// </summary>
    public void Return(Dx12TransientTexture texture, Dx12Usage lastUsage)
    {
        if (!texture.Rented || texture.Returned)
            return;
        texture.Usage = lastUsage;
        texture.Returned = true;
        texture.FinishedSync = 0;
        var bytes = texture.Size > 0 ? texture.Size : texture.FootprintBytes;
        _used = _used >= bytes ? _used - bytes : 0;
        if (texture.IsCommitted)
            return;
        _returned.Add(texture);
        Free(texture.Offset, texture.Size);
    }

    /// <summary>
    /// Records the barriers that make <paramref name="texture"/> usable as <paramref name="usage"/> with its old contents discarded: every
    /// returned texture sharing its memory this frame is finished first (enhanced: NO_ACCESS, and the texture's discard waits for the sync
    /// scope of each one's last use, including those an earlier activation finished; legacy: an aliasing barrier for any resource).
    /// </summary>
    public void Activate(Dx12CommandList list, Dx12TransientTexture texture, Dx12Usage usage)
    {
        if (_gpu.Capabilities.EnhancedBarriers)
        {
            var waitFor = D3D12.SyncNone;
            if (texture.ReusedInFrame)
            {
                if (texture.Usage != Dx12Usage.Undefined)
                {
                    var ownSync = Dx12Usages.Enhanced(texture.Usage).Sync;
                    list.Alias(texture.Resource, texture.Usage, 0, Dx12Usage.Undefined);
                    texture.Usage = Dx12Usage.Undefined;
                    waitFor |= ownSync;
                }

                waitFor |= texture.FinishedSync;
                texture.FinishedSync = 0;
                texture.ReusedInFrame = false;
            }

            foreach (var previous in _returned)
            {
                if (previous == texture || !Overlaps(previous, texture))
                    continue;
                if (previous.Usage != Dx12Usage.Undefined)
                {
                    previous.FinishedSync = Dx12Usages.Enhanced(previous.Usage).Sync;
                    list.Alias(previous.Resource, previous.Usage, 0, Dx12Usage.Undefined);
                    previous.Usage = Dx12Usage.Undefined;
                }

                waitFor |= previous.FinishedSync;
            }

            list.Discard(texture.Resource, usage, waitFor);
        }
        else
        {
            texture.ReusedInFrame = false;
            if (!texture.IsCommitted)
                list.Alias(0, Dx12Usage.Undefined, texture.Resource, usage);
            var before = texture.Usage == Dx12Usage.Undefined ? Dx12Usage.Common : texture.Usage;
            if (usage is Dx12Usage.RenderTarget or Dx12Usage.UnorderedAccess)
            {
                // Every transient texture is render-target capable, and DiscardResource needs such a texture in RENDER_TARGET: it is
                // discarded there, then moved on to the usage asked.
                list.Texture(texture.Resource, before, Dx12Usage.RenderTarget);
                list.FlushBarriers();
                list.List.DiscardResource(texture.Resource);
                list.Texture(texture.Resource, Dx12Usage.RenderTarget, usage);
            }
            else
            {
                list.Texture(texture.Resource, before, usage);
            }
        }

        texture.Usage = usage;
    }

    /// <summary>A later pass of the frame uses the texture differently (records the transition).</summary>
    public static void Use(Dx12CommandList list, Dx12TransientTexture texture, Dx12Usage usage)
    {
        list.Texture(texture.Resource, texture.Usage, usage);
        texture.Usage = usage;
    }

    private Dx12TransientTexture Hand(Dx12TransientTexture texture)
    {
        var reusedInFrame = texture.Returned;
        texture.Rented = true;
        texture.Returned = false;
        texture.ReusedInFrame = reusedInFrame;
        texture.LastFrame = _frame;
        var bytes = texture.Size > 0 ? texture.Size : texture.FootprintBytes;
        _frameRentals++;
        _frameRequestedBytes += bytes;
        _used += bytes;
        _framePeakLiveBytes = Math.Max(_framePeakLiveBytes, _used);
        _highWater = Math.Max(_highWater, _used);

        if (!texture.IsCommitted)
        {
            for (var i = 0; i < _returned.Count; i++)
            {
                if (Overlaps(_returned[i], texture))
                {
                    _frameAliasedReuses++;
                    break;
                }
            }
        }

        if (reusedInFrame)
            _returned.Remove(texture);

        return texture;
    }

    // The placed resource and its views at [offset, offset + size), the interval FirstFit took. On any failure (the resource, a view) the
    // views and the resource made so far go and the interval is free again before the exception leaves: nothing recorded has seen them,
    // so they go at once (F3).
    private Dx12TransientTexture Place(in ResourceDesc desc, ulong offset, ulong size)
    {
        nint created = 0;
        Dx12TransientTexture? texture = null;
        try
        {
            nint resource;
            int hr;
            if (_gpu.Capabilities.EnhancedBarriers)
            {
                var desc1 = ResourceDesc1.From(desc);
                hr = new D3D12DeviceRef(_gpu.Device10Pointer).CreatePlacedResource2(_heap, offset, desc1, D3D12.LayoutUndefined, null, out resource);
                if (hr < 0)
                    hr = new D3D12DeviceRef(_gpu.Device10Pointer).CreatePlacedResource2(_heap, offset, desc1, D3D12.LayoutCommon, null, out resource);
            }
            else
            {
                hr = _gpu.Device.CreatePlacedResource(_heap, offset, desc, D3D12.StateCommon, null, out resource);
            }

            Com.Check(hr, "CreatePlacedResource (transient)");
            created = resource;
            texture = new Dx12TransientTexture(created, desc, offset, size, committed: false);
            Describe(texture);
            return texture;
        }
        catch
        {
            if (texture is not null)
                Release(texture);
            else
                Com.Release(ref created);
            Free(offset, size);
            throw;
        }
    }

    // A committed texture of its own for a frame that did not fit; a failed view releases the views made so far and the texture (F3).
    private Dx12TransientTexture Committed(in ResourceDesc desc, ulong footprintBytes)
    {
        var hr = _gpu.Capabilities.EnhancedBarriers
            ? new D3D12DeviceRef(_gpu.Device10Pointer).CreateCommittedResource3(D3D12.Heap(D3D12.HeapTypeDefault), D3D12.HeapFlagNone, ResourceDesc1.From(desc), D3D12.LayoutCommon, null, out var resource)
            : _gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeDefault), D3D12.HeapFlagNone, desc, D3D12.StateCommon, null, out resource);
        Com.Check(hr, "CreateCommittedResource (transient overflow)");
        _gpu.CountTexture();
        Dx12TransientTexture? texture = null;
        try
        {
            texture = new Dx12TransientTexture(resource, desc, 0, 0, committed: true) { FootprintBytes = footprintBytes };
            Describe(texture);
            _committed.Add((texture, _frame));
        }
        catch
        {
            if (texture is not null)
                Release(texture);
            else
                Com.Release(ref resource);
            throw;
        }

        return Hand(texture);
    }

    // Each view is counted in ViewsHeld as soon as its slot is taken (before it is written), so Release gives back exactly those taken.
    private void Describe(Dx12TransientTexture texture)
    {
        var descriptors = _gpu.Descriptors;
        DescribeFault?.Invoke(texture, 0);
        texture.Srv = descriptors.AllocatePersistent();
        texture.ViewsHeld = 1;
        descriptors.WriteTexture2DSrv(texture.Srv, texture.Resource, texture.Format);
        DescribeFault?.Invoke(texture, 1);
        texture.Uav = descriptors.AllocatePersistent();
        texture.ViewsHeld = 2;
        descriptors.WriteTexture2DUav(texture.Uav, texture.Resource, texture.Format);
        DescribeFault?.Invoke(texture, 2);
        texture.Rtv = descriptors.AllocateRtv();
        texture.ViewsHeld = 3;
        descriptors.WriteRtv(texture.Rtv, texture.Resource, texture.Format);
        DescribeFault?.Invoke(texture, 3);
    }

    // The views it holds (all three once described; those taken so far when Describe failed), then the resource. Idempotent.
    private void Release(Dx12TransientTexture texture)
    {
        var descriptors = _gpu.Descriptors;
        if (texture.ViewsHeld >= 1)
            descriptors.FreePersistent(texture.Srv);
        if (texture.ViewsHeld >= 2)
            descriptors.FreePersistent(texture.Uav);
        if (texture.ViewsHeld >= 3)
            descriptors.FreeRtv(texture.Rtv);
        texture.ViewsHeld = 0;
        var resource = texture.Resource;
        Com.Release(ref resource);
        texture.Resource = 0;
    }

    // The heap at Capacity (first frame) or grown to fit the last frame. F9 (Pass 6.0A4): the current frame's list (not submitted yet) may
    // still use what the old heap holds, so its placed resources, their views and the heap retire with that list's fence (GpuFrame.Retire)
    // instead of a queue-idle wait that only covers submitted work (and stalled the frame).
    private void Grow()
    {
        if (_heap != 0)
        {
            foreach (var texture in _placed)
                Retire(texture);
            _placed.Clear();
            GpuFrame.Retire(_gpu, new RetiredHeap(_heap));
            _heap = 0;
            Capacity = Round(Math.Max(Capacity * 2, _highWater + _highWater / 4));
        }

        _overflowed = false;
        var flags = (_gpu.Capabilities.ResourceHeapTier >= D3D12.ResourceHeapTier2 ? D3D12.HeapFlagAllowAllBuffersAndTextures : D3D12.HeapFlagAllowOnlyRtDsTextures)
                    | D3D12.HeapFlagCreateNotZeroed;
        var desc = new HeapDesc { SizeInBytes = Capacity, Properties = D3D12.Heap(D3D12.HeapTypeDefault), Alignment = Alignment, Flags = flags };
        if (_gpu.Device.CreateHeap(desc, out _heap) < 0)
        {
            desc.Flags &= ~D3D12.HeapFlagCreateNotZeroed;
            Com.Check(_gpu.Device.CreateHeap(desc, out _heap), "CreateHeap (transient)");
        }

        D3D12.Name(_heap, "HandPeg transient heap");
    }

    // ----- Free intervals (sorted by offset, merged) -----

    private ulong FirstFit(ulong size)
    {
        for (var i = 0; i < _free.Count; i++)
        {
            var (offset, room) = _free[i];
            if (room < size)
                continue;
            _free[i] = (offset + size, room - size);
            if (_free[i].Size == 0)
                _free.RemoveAt(i);
            return offset;
        }

        return ulong.MaxValue;
    }

    // Takes exactly [offset, offset + size) when it lies inside one free interval.
    private bool Take(ulong offset, ulong size)
    {
        for (var i = 0; i < _free.Count; i++)
        {
            var (start, room) = _free[i];
            if (offset < start || offset + size > start + room)
                continue;
            _free.RemoveAt(i);
            if (offset > start)
                _free.Insert(i++, (start, offset - start));
            if (offset + size < start + room)
                _free.Insert(i, (offset + size, start + room - offset - size));
            return true;
        }

        return false;
    }

    private void Free(ulong offset, ulong size)
    {
        var at = 0;
        while (at < _free.Count && _free[at].Offset < offset)
            at++;
        _free.Insert(at, (offset, size));
        if (at + 1 < _free.Count && _free[at].Offset + _free[at].Size == _free[at + 1].Offset)
        {
            _free[at] = (_free[at].Offset, _free[at].Size + _free[at + 1].Size);
            _free.RemoveAt(at + 1);
        }

        if (at > 0 && _free[at - 1].Offset + _free[at - 1].Size == _free[at].Offset)
        {
            _free[at - 1] = (_free[at - 1].Offset, _free[at - 1].Size + _free[at].Size);
            _free.RemoveAt(at);
        }
    }

    private static bool Overlaps(Dx12TransientTexture a, Dx12TransientTexture b) =>
        !a.IsCommitted && !b.IsCommitted && a.Offset < b.Offset + b.Size && b.Offset < a.Offset + a.Size;

    private static bool Same(in ResourceDesc a, in ResourceDesc b) =>
        a.Width == b.Width && a.Height == b.Height && a.Format == b.Format && a.Flags == b.Flags && a.MipLevels == b.MipLevels;

    private static ulong Round(ulong bytes) => (Math.Max(bytes, 1) + Alignment - 1) & ~(Alignment - 1);

    public void Dispose()
    {
        foreach (var texture in _placed)
            Release(texture);
        _placed.Clear();
        foreach (var (texture, _) in _committed)
            Release(texture);
        _committed.Clear();
        Com.Release(ref _heap);
    }
}
