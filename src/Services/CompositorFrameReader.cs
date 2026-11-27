using System.Runtime.InteropServices;
using HandPegApp.Compositor;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using D3D12Native = HandPegApp.Compositor.Native.D3D12;

namespace HandPegApp.Services;

/// <summary>
/// Client side of the compositor output (Pass 6.0A3: pure Direct3D 12). <see cref="GpuPresenter"/>, a bare D3D12 device on the worker's
/// adapter, opens the generation's shared output slots by NT-handle name and its shared output fence. <see cref="OutputSlotGate"/> decides
/// which slot may be read: the newest presented one, claimed before any read and released only once the copy has run on the GPU. A copy is
/// submitted only after the worker's frame in the slot is whole (the output fence at the slot's content sequence): the presenter's queue
/// waits on that fence before the copy, and never waits on a value the worker has not reached yet, so a lost worker cannot hang it. No
/// keyed mutex, no D3D11.
/// <para>Hot path: GpuViewport copies the presented slot into its swap chain (<see cref="CopyPresentedCentered"/>, VRAM only); side
/// windows' Live Video Preview copies the canvas region (<see cref="CopyPresentedRegionTo"/>). <see cref="TryRead"/> reads back to the CPU
/// for goldens and diagnostics only.</para>
/// <para>Frames may be smaller than their texture (a resized player reuses the ring while it fits): copies use the slot's content size
/// (<see cref="ContentSize"/>), read while the slot is claimed. One thread (the frame pump) uses a reader.</para>
/// </summary>
public sealed unsafe class CompositorFrameReader : IDisposable
{
    private readonly CompositorClient _client;
    private GpuPresenter? _presenter;
    private PresentList? _list;
    private int _generation = -1;
    private readonly nint[] _opened = new nint[CompositorProtocol.OutputRing];
    private Dx12Fence? _outputFence;

    // Opened texture size (the ring of the current generation).
    private (int Width, int Height) _ring;

    // The claim of a copy submitted on the presenter's queue: released once the presenter fence passes _claimDone (the GPU ran the copy).
    private bool _claimHeld;

    // A10 (Pass 6.0A4): the claimed slot's output-fence value (OutputSlotFences): what the copy of it waits for.
    private ulong _claimFence;
    private ulong _claimDone;

    public CompositorFrameReader(CompositorClient client) => _client = client;

    /// <summary>The sequence number of the frame read last.</summary>
    public long Sequence { get; private set; }

    /// <summary>
    /// True when the last <see cref="CopyPresentedCentered"/> or <see cref="CopyPresentedRegionTo"/> skipped a capture frame (scopes,
    /// thumbnail, tab still) not meant for display; the caller treats it as consumed and shows the next.
    /// </summary>
    internal bool SkippedReadback { get; private set; }

    /// <summary>The presentation device (null until first open): its DIRECT queue hosts the GPU viewport's swap chains.</summary>
    internal GpuPresenter? Presenter => _presenter;

    /// <summary>Opens or reopens the worker output (new generation, lost device); false when none exists.</summary>
    internal bool Ready() => Open();

    private bool Open()
    {
        ref var control = ref _client.Memory.Control;
        var generation = Volatile.Read(ref control.OutputGeneration);
        if (generation <= 0 || !GpuPreviewEngine.Presents(control))
            return false;
        // A11 (Pass 6.0A4): Lost is checked before the early return, so a presenter whose own device was lost (worker healthy, generation
        // unchanged) reopens on a new device instead of failing every turn until the worker respawns.
        if (_presenter is not null && generation == _generation && !Lost(_presenter))
            return true;

        // New generation (respawn, resize): textures and fence are new, and the device may be lost (TDR removes all devices on the
        // adapter) or on another adapter (WARP fallback).
        Close();
        if (_presenter is not null && (Lost(_presenter) || _presenter.AdapterLuid != control.AdapterLuid))
            DisposeDevice();

        if (_presenter is null)
        {
            _presenter = GpuPresenter.Create(control.AdapterLuid, allowWarp: control.IsSoftwareDevice != 0);
            _list = new PresentList(_presenter);
        }

        for (var i = 0; i < _opened.Length; i++)
        {
            _opened[i] = _presenter.OpenOutputTexture(CompositorProtocol.OutputTexture(_client.BaseName, generation, i));
            if (_opened[i] == 0)
            {
                Close();
                return false;
            }
        }

        _outputFence = _presenter.OpenOutputFence(CompositorProtocol.OutputFence(_client.BaseName, generation));
        if (_outputFence is null)
        {
            Close();
            return false;
        }

        // Ring size from its textures (not control.OutputWidth, which may already describe a newer ring); kept only if no newer ring appeared.
        var desc = new D3D12ResourceRef(_opened[0]).GetDesc();
        _ring = ((int)desc.Width, (int)desc.Height);
        if (Volatile.Read(ref control.OutputGeneration) != generation)
        {
            Close();
            return false;
        }

        _generation = generation;
        return true;
    }

    private static bool Lost(GpuPresenter presenter) => presenter.DevicePointer == 0 || presenter.Device.GetDeviceRemovedReason() < 0;

    /// <summary>
    /// Content size of output slot <paramref name="index"/>, clamped to the opened textures. Exact only while the slot is claimed; 0 x 0 when
    /// last drawn into a different ring (a new ring pending).
    /// </summary>
    internal (int Width, int Height) ContentSize(int index)
    {
        ref var control = ref _client.Memory.Control;
        if (control.OutputContentTag(index) >> 1 != _generation)
            return (0, 0);

        // Validate against the opened textures, not the control block's ring size (which may be newer).
        var (width, height) = control.OutputContentWritten(index);
        return width <= 0 || height <= 0 ? _ring : (Math.Min(width, _ring.Width), Math.Min(height, _ring.Height));
    }

    /// <summary>A frame read back (a capture) in the slot: never the player's or a mirror's to show.</summary>
    internal bool ReadbackIn(int index) => (_client.Memory.Control.OutputContentTag(index) & 1) != 0;

    /// <summary>
    /// Zero-copy player path: copies the presented frame into back buffer <paramref name="destination"/> (BGRA8, <paramref name="targetWidth"/>
    /// x <paramref name="targetHeight"/>, in PRESENT state). Exact size match is one CopyResource; otherwise the frame is centred 1:1, never
    /// scaled (GpuViewport.CenteredCopy), after clearing the margins to black when <paramref name="clearMargins"/>. Waits up to
    /// <paramref name="milliseconds"/> for the worker's frame and the previous copy. The swap chain's Present follows on the same queue.
    /// </summary>
    internal bool CopyPresentedCentered(nint destination, bool clearMargins, int targetWidth, int targetHeight, uint milliseconds = 16)
    {
        if (!Claim(milliseconds, out var index, out var sequence))
            return false;
        var submitted = false;
        try
        {
            var content = ContentSize(index);
            if (content.Width < 1 || content.Height < 1)
                return false;
            var list = _list!.Begin();
            var clear = clearMargins && (content.Width < targetWidth || content.Height < targetHeight);
            if (clear)
            {
                Transition(list, destination, D3D12Native.StatePresent, D3D12Native.StateRenderTarget);
                var black = stackalloc float[4] { 0, 0, 0, 1 };
                list.ClearRenderTargetView(_list.Rtv(destination), black);
                Transition(list, destination, D3D12Native.StateRenderTarget, D3D12Native.StateCopyDest);
            }
            else
            {
                Transition(list, destination, D3D12Native.StatePresent, D3D12Native.StateCopyDest);
            }

            if (content == _ring && content == (targetWidth, targetHeight))
            {
                list.CopyResource(destination, _opened[index]);
            }
            else
            {
                var (left, top, right, bottom, x, y) = GpuViewport.CenteredCopy(content.Width, content.Height, targetWidth, targetHeight);
                if (right > left && bottom > top)
                    CopyRegion(list, destination, (uint)x, (uint)y, _opened[index], left, top, right, bottom);
            }

            Transition(list, destination, D3D12Native.StateCopyDest, D3D12Native.StatePresent);
            Submitted(_list.Submit(_outputFence!, _claimFence));
            submitted = true;
            Sequence = sequence;
            return true;
        }
        finally
        {
            if (!submitted)
                Unclaim();
        }
    }

    /// <summary>
    /// Copies a frame rectangle (clamped to content size) to (<paramref name="x"/>, <paramref name="y"/>) of back buffer
    /// <paramref name="destination"/> (BGRA8, PRESENT state) for side window Live Video Preview (canvas without letterbox). Waits up to
    /// <paramref name="milliseconds"/> (0: no wait; false if busy or empty).
    /// </summary>
    internal bool CopyPresentedRegionTo(nint destination, int left, int top, int right, int bottom, uint milliseconds = 0, int x = 0, int y = 0)
    {
        if (!Claim(milliseconds, out var index, out var sequence))
            return false;
        var submitted = false;
        try
        {
            var (width, height) = ContentSize(index);
            (left, top) = (Math.Max(0, Math.Min(left, width)), Math.Max(0, Math.Min(top, height)));
            (right, bottom) = (Math.Max(left, Math.Min(right, width)), Math.Max(top, Math.Min(bottom, height)));
            if (right - left < 1 || bottom - top < 1)
                return false;

            var list = _list!.Begin();
            Transition(list, destination, D3D12Native.StatePresent, D3D12Native.StateCopyDest);
            CopyRegion(list, destination, (uint)Math.Max(x, 0), (uint)Math.Max(y, 0), _opened[index], left, top, right, bottom);
            Transition(list, destination, D3D12Native.StateCopyDest, D3D12Native.StatePresent);
            Submitted(_list.Submit(_outputFence!, _claimFence));
            submitted = true;
            Sequence = sequence;
            return true;
        }
        finally
        {
            if (!submitted)
                Unclaim();
        }
    }

    /// <summary>
    /// CPU readback of the presented frame (BGRA8, packed rows) at its content size; tests and diagnostics only (blocks for the copy).
    /// </summary>
    public bool TryRead(out byte[] bgra, out int width, out int height)
    {
        bgra = [];
        (width, height) = (0, 0);
        if (!Claim(1000, out var index, out var sequence, presentOnly: false))
            return false;
        try
        {
            (width, height) = ContentSize(index);
            if (width < 1 || height < 1)
                return false;
            var pixels = ReadRegion(index, sequence, 0, 0, width, height, out var footprint);
            if (pixels == 0)
                return false;
            try
            {
                bgra = new byte[width * height * 4];
                GpuFrame.CopyOut(pixels, footprint, bgra, width * 4, width * 4, height);
            }
            finally
            {
                Com.Release(ref pixels);
            }

            // The claimed slot's own scene number, read under its claim with the copy (UGLY-07).
            Sequence = sequence;
            return true;
        }
        finally
        {
            Unclaim();
        }
    }

    /// <summary>
    /// Immediate decimated readback of <paramref name="region"/> (every <paramref name="step"/>-th pixel) for a background tab's playhead
    /// still; the readback buffer is released afterwards. False for capture frames or no frame.
    /// </summary>
    internal bool TryReadStill(Func<int, int, (int Left, int Top, int Right, int Bottom)> region, Func<int, int, int> step, out byte[] bgra, out int width, out int height)
    {
        bgra = [];
        (width, height) = (0, 0);
        if (!Claim(16, out var index, out var sequence))
            return false;
        nint pixels = 0;
        int every;
        PlacedSubresourceFootprint footprint;
        try
        {
            var content = ContentSize(index);
            var (l, t, r, b) = region(content.Width, content.Height);
            var (left, top) = (Math.Clamp(l, 0, content.Width), Math.Clamp(t, 0, content.Height));
            var (right, bottom) = (Math.Clamp(r, left, content.Width), Math.Clamp(b, top, content.Height));
            if (right - left < 2 || bottom - top < 2)
                return false;
            every = Math.Max(step(right - left, bottom - top), 1);
            (width, height) = ((right - left) / every, (bottom - top) / every);
            if (width < 1 || height < 1)
                return false;
            pixels = ReadRegion(index, sequence, left, top, right, bottom, out footprint);
            if (pixels == 0)
                return false;
        }
        finally
        {
            Unclaim();
        }

        try
        {
            Com.Check(new D3D12ResourceRef(pixels).Map(false, out var mapped), "Map (still)");
            try
            {
                bgra = new byte[width * height * 4];
                var into = MemoryMarshal.Cast<byte, uint>(bgra.AsSpan());
                for (var y = 0; y < height; y++)
                {
                    var row = new ReadOnlySpan<uint>((byte*)mapped + (long)footprint.Offset + (long)y * every * footprint.RowPitch, width * every);
                    var line = into.Slice(y * width, width);
                    for (var x = 0; x < width; x++)
                        line[x] = row[x * every];
                }
            }
            finally
            {
                new D3D12ResourceRef(pixels).Unmap();
            }
        }
        finally
        {
            Com.Release(ref pixels);
        }

        return true;
    }

    // Copies (left, top)-(right, bottom) of claimed slot `index` into a new readback buffer and waits (bounded) for it; 0 when the copy did
    // not finish. The caller releases the buffer.
    private nint ReadRegion(int index, long sequence, int left, int top, int right, int bottom, out PlacedSubresourceFootprint footprint)
    {
        var (width, height) = ((uint)(right - left), (uint)(bottom - top));
        var rowPitch = (width * 4 + 255) & ~255u;
        footprint = new PlacedSubresourceFootprint { Format = DxgiFormat.B8G8R8A8Unorm, Width = width, Height = height, Depth = 1, RowPitch = rowPitch };
        Com.Check(_presenter!.Device.CreateCommittedResource(D3D12Native.Heap(D3D12Native.HeapTypeReadback), D3D12Native.HeapFlagNone, D3D12Native.Buffer((ulong)rowPitch * height),
            D3D12Native.StateCopyDest, null, out var buffer), "CreateCommittedResource (frame readback)");
        try
        {
            var list = _list!.Begin();
            var to = new TextureCopyLocation
            {
                Resource = buffer,
                Type = TextureCopyLocation.TypePlacedFootprint,
                FootprintFormat = footprint.Format,
                FootprintWidth = width,
                FootprintHeight = height,
                FootprintDepth = 1,
                FootprintRowPitch = rowPitch,
            };
            var from = new TextureCopyLocation { Resource = _opened[index], Type = TextureCopyLocation.TypeSubresourceIndex };
            var box = new Box { Left = (uint)left, Top = (uint)top, Right = (uint)right, Bottom = (uint)bottom, Back = 1 };
            list.CopyTextureRegion(&to, 0, 0, 0, &from, &box);
            var done = _list.Submit(_outputFence!, _claimFence);
            Submitted(done);
            if (!_presenter.Fence.Wait(done, 1000))
            {
                // A11 (Pass 6.0A4): the copy may still run: the buffer goes once the presenter fence passes it, never under the GPU.
                RetireBuffer(ref buffer, done);
                return 0;
            }

            return buffer;
        }
        catch
        {
            Com.Release(ref buffer);
            throw;
        }
    }

    /// <summary>
    /// Goldens: a BGRA8 render target on the presentation device (in PRESENT, like a back buffer) cleared to (<paramref name="r"/>,
    /// <paramref name="g"/>, <paramref name="b"/>, <paramref name="a"/>); 0 before the first open. The caller releases it.
    /// </summary>
    internal nint CreateTargetForTests(int width, int height, float r, float g, float b, float a)
    {
        if (_presenter is not { } presenter || _list is null)
            return 0;
        var desc = D3D12Native.Texture2D(width, height, DxgiFormat.B8G8R8A8Unorm, D3D12Native.ResourceFlagAllowRenderTarget);
        Com.Check(presenter.Device.CreateCommittedResource(D3D12Native.Heap(D3D12Native.HeapTypeDefault), D3D12Native.HeapFlagNone, desc, D3D12Native.StatePresent, null, out var target),
            "CreateCommittedResource (test target)");
        var list = _list.Begin();
        Transition(list, target, D3D12Native.StatePresent, D3D12Native.StateRenderTarget);
        var rgba = stackalloc float[4] { r, g, b, a };
        list.ClearRenderTargetView(_list.Rtv(target), rgba);
        Transition(list, target, D3D12Native.StateRenderTarget, D3D12Native.StatePresent);
        _ = presenter.Fence.Wait(_list.Submit(null, 0), 5000);
        return target;
    }

    /// <summary>Goldens: <paramref name="target"/> (BGRA8, in PRESENT) read back as packed rows (blocks for the copy).</summary>
    internal byte[] ReadTargetForTests(nint target, int width, int height)
    {
        var rowPitch = ((uint)width * 4 + 255) & ~255u;
        var footprint = new PlacedSubresourceFootprint { Format = DxgiFormat.B8G8R8A8Unorm, Width = (uint)width, Height = (uint)height, Depth = 1, RowPitch = rowPitch };
        Com.Check(_presenter!.Device.CreateCommittedResource(D3D12Native.Heap(D3D12Native.HeapTypeReadback), D3D12Native.HeapFlagNone, D3D12Native.Buffer((ulong)rowPitch * (uint)height),
            D3D12Native.StateCopyDest, null, out var buffer), "CreateCommittedResource (test readback)");
        try
        {
            var list = _list!.Begin();
            Transition(list, target, D3D12Native.StatePresent, D3D12Native.StateCopySource);
            var to = new TextureCopyLocation
            {
                Resource = buffer,
                Type = TextureCopyLocation.TypePlacedFootprint,
                FootprintFormat = footprint.Format,
                FootprintWidth = footprint.Width,
                FootprintHeight = footprint.Height,
                FootprintDepth = 1,
                FootprintRowPitch = rowPitch,
            };
            var from = new TextureCopyLocation { Resource = target, Type = TextureCopyLocation.TypeSubresourceIndex };
            list.CopyTextureRegion(&to, 0, 0, 0, &from, null);
            Transition(list, target, D3D12Native.StateCopySource, D3D12Native.StatePresent);
            _ = _presenter.Fence.Wait(_list.Submit(null, 0), 5000);
            var pixels = new byte[width * height * 4];
            GpuFrame.CopyOut(buffer, footprint, pixels, width * 4, width * 4, height);
            return pixels;
        }
        finally
        {
            Com.Release(ref buffer);
        }
    }

    private static void Transition(D3D12ListRef list, nint resource, uint before, uint after)
    {
        var barrier = ResourceBarrier.Transition(resource, before, after);
        list.ResourceBarrier(1, &barrier);
    }

    private static void CopyRegion(D3D12ListRef list, nint destination, uint x, uint y, nint source, int left, int top, int right, int bottom)
    {
        var to = new TextureCopyLocation { Resource = destination, Type = TextureCopyLocation.TypeSubresourceIndex };
        var from = new TextureCopyLocation { Resource = source, Type = TextureCopyLocation.TypeSubresourceIndex };
        var box = new Box { Left = (uint)left, Top = (uint)top, Right = (uint)right, Bottom = (uint)bottom, Back = 1 };
        list.CopyTextureRegion(&to, x, y, 0, &from, &box);
    }

    // ----- Slot claims (OutputSlotGate) -----

    /// <summary>
    /// Claims the newest presented slot for a read: the previous copy's claim is released first (once the GPU ran it), then the newest slot
    /// is claimed and its frame awaited (the output fence at its content sequence, up to <paramref name="milliseconds"/>). False when no frame
    /// is ready: nothing presented, a readback in the slot (<see cref="SkippedReadback"/>, when <paramref name="presentOnly"/>), the worker
    /// still drawing it, or the device lost.
    /// </summary>
    private bool Claim(uint milliseconds, out int index, out long sequence, bool presentOnly = true)
    {
        (index, sequence) = (-1, 0);
        SkippedReadback = false;
        if (!Open() || !Settle(milliseconds))
            return false;
        ref var control = ref _client.Memory.Control;
        if (!OutputSlotGate.TryClaimRead(ref control, out index, out sequence))
        {
            // A capture frame in the newest slot is consumed, never shown (the gate refuses readbacks for presentation).
            var newest = Math.Clamp(Volatile.Read(ref control.PresentedIndex), 0, CompositorProtocol.OutputRing - 1);
            if (presentOnly && Volatile.Read(ref control.PresentedSequence) != 0 && ReadbackIn(newest) && control.OutputContentTag(newest) >> 1 == _generation)
                SkippedReadback = true;
            else if (!presentOnly && ReadbackIn(newest))
                return ClaimReadback(ref control, newest, milliseconds, out index, out sequence);
            return false;
        }

        // F1 (Pass 6.0A4): a ring resized between Open and the claim holds the next generation's slots; its fence values belong to a
        // fence this reader has not opened, so the claim is dropped before any fence value is read or waited on.
        if (control.OutputContentTag(index) >> 1 != _generation)
        {
            OutputSlotGate.ReleaseRead(ref control);
            (index, sequence) = (-1, 0);
            return false;
        }

        _claimFence = OutputSlotFences.Read(ref control, index);
        if (WaitForFrame(_claimFence, milliseconds))
            return true;
        OutputSlotGate.ReleaseRead(ref control);
        return false;
    }

    // TryRead (goldens, diagnostics) also reads a capture frame: claimed directly, since the gate's presentation claim refuses readbacks.
    private bool ClaimReadback(ref ControlBlock control, int newest, uint milliseconds, out int index, out long sequence)
    {
        (index, sequence) = (-1, 0);
        Interlocked.Exchange(ref control.OutputReadSlot, newest + 1);

        // A11 (Pass 6.0A4): the write claim first (Dekker: the read claim is published above), then the content the worker published.
        if (Volatile.Read(ref control.OutputWriteSlot) == newest + 1)
        {
            OutputSlotGate.ReleaseRead(ref control);
            return false;
        }

        // F1: the claimed slot must belong to the opened generation before its fence value is read (a resize swaps the fence).
        if (control.OutputContentTag(newest) >> 1 != _generation)
        {
            OutputSlotGate.ReleaseRead(ref control);
            return false;
        }

        var content = control.OutputContentSequence(newest);
        _claimFence = OutputSlotFences.Read(ref control, newest);
        if (content <= 0 || !WaitForFrame(_claimFence, milliseconds))
        {
            OutputSlotGate.ReleaseRead(ref control);
            return false;
        }

        (index, sequence) = (newest, content);
        return true;
    }

    // The worker's frame in a claimed slot is whole once the output fence reaches the slot's value (OutputSlotFences, A10): waited on the CPU (bounded) so the
    // presenter's queue never waits on a value the worker has not reached (a lost worker would hang it forever).
    private bool WaitForFrame(ulong sequence, uint milliseconds)
    {
        try
        {
            return _outputFence!.Completed >= sequence || _outputFence.Wait(sequence, (int)milliseconds);
        }
        catch (GpuException)
        {
            return false;
        }
    }

    // A copy of the claimed slot was submitted: its claim is held until the presenter fence passes `done`.
    private void Submitted(ulong done) => (_claimHeld, _claimDone) = (true, done);

    // Releases a claim nothing was submitted for.
    private void Unclaim()
    {
        if (_claimHeld)
            return;
        OutputSlotGate.ReleaseRead(ref _client.Memory.Control);
    }

    /// <summary>
    /// Releases the last copy's claim once its copy has run (waiting up to <paramref name="milliseconds"/>); false while it still runs. A
    /// presenter that never finishes (a lost device) is dropped and made again on the next open.
    /// </summary>
    private bool Settle(uint milliseconds)
    {
        // F2 (Pass 6.0A4): retired buffers and slots whose copies the presenter fence has passed go during normal progress, not only at Close.
        CollectRetired();
        if (!_claimHeld)
            return true;
        var done = _presenter is not { } presenter || Lost(presenter) || presenter.Fence.Wait(_claimDone, (int)Math.Max(milliseconds, 1));
        if (!done && _presenter is { } stuck && Lost(stuck))
            done = true;
        if (!done)
            return false;
        _claimHeld = false;
        OutputSlotGate.ReleaseRead(ref _client.Memory.Control);
        return true;
    }

    /// <summary>Waits (bounded) until every copy submitted on the presenter's queue has run: before a swap chain is resized or released.</summary>
    internal void WaitIdle()
    {
        if (_presenter is { } presenter && !Lost(presenter))
        {
            try
            {
                _ = presenter.Fence.Wait(presenter.Signal(), 1000);
            }
            catch (GpuException)
            {
                // Removed meanwhile: nothing more runs on its queue.
            }
        }

        _ = Settle(0);
        CollectRetired();
    }

    private void Close()
    {
        WaitIdle();

        // F2 (Pass 6.0A4): a claim whose copy outlived WaitIdle's bound is kept (Settle releases it once the presenter fence passes it, or
        // DisposeDevice with the device), so the worker never redraws a slot the presenter's queue may still copy; a lost device's goes now.
        if (_claimHeld && (_presenter is not { } claimant || Lost(claimant)))
        {
            _claimHeld = false;
            OutputSlotGate.ReleaseRead(ref _client.Memory.Control);
        }

        // A11 (Pass 6.0A4): slots a copy that outlived WaitIdle's bound may still read are retired to the presenter fence, not released.
        var pending = _presenter is { } presenter && !Lost(presenter) && presenter.Fence.Completed < presenter.Fence.LastSignaled ? presenter.Fence.LastSignaled : 0;
        for (var i = 0; i < _opened.Length; i++)
        {
            if (pending != 0)
                RetireBuffer(ref _opened[i], pending);
            else
                Com.Release(ref _opened[i]);
        }

        _outputFence?.Dispose();
        _outputFence = null;
        _generation = -1;
    }

    // A11 (Pass 6.0A4): readback buffers and output slots a timed-out copy may still touch, released once the presenter fence passes it (all
    // of them when the device goes).
    private readonly List<(nint Resource, ulong Done)> _retired = [];

    private void RetireBuffer(ref nint resource, ulong done)
    {
        if (resource != 0)
            _retired.Add((resource, done));
        resource = 0;
    }

    private void CollectRetired(bool all = false)
    {
        if (_retired.Count == 0)
            return;
        var completed = all || _presenter is not { } presenter || Lost(presenter) ? ulong.MaxValue : presenter.Fence.Completed;
        for (var i = _retired.Count - 1; i >= 0; i--)
        {
            if (_retired[i].Done <= completed)
            {
                var resource = _retired[i].Resource;
                Com.Release(ref resource);
                _retired.RemoveAt(i);
            }
        }
    }

    private void DisposeDevice()
    {
        // F2 (Pass 6.0A4): the list's bounded wait for its last copies runs first; retired buffers and slots are then released only when the
        // presenter's queue has passed them or its device is lost, and kept (leaked, never freed under the GPU) when a live device timed out,
        // as GpuDevice.Dispose keeps its textures. A claim Close kept goes with the device: no copy it guards can be shown any more.
        _list?.Dispose();
        _list = null;
        var idle = _retired.Count == 0 || _presenter is not { } presenter || Lost(presenter) || presenter.Fence.Completed >= _retired.Max(r => r.Done);
        _presenter?.Dispose();
        _presenter = null;
        if (idle)
        {
            CollectRetired(all: true);
        }
        else
        {
            GpuNativeBreadcrumbs.Mark("Presenter", $"not idle at Dispose: {_retired.Count} retired copies kept, not freed under the GPU");
            _retired.Clear();
        }

        if (_claimHeld)
        {
            _claimHeld = false;
            OutputSlotGate.ReleaseRead(ref _client.Memory.Control);
        }
    }

    public void Dispose()
    {
        Close();
        DisposeDevice();
    }

    /// <summary>
    /// The reader's copy commands on the presenter's DIRECT queue: a graphics list over three allocators (each reused once the presenter
    /// fence passes its last submission) and a one-entry CPU RTV heap for the back-buffer clear (the view is read when the clear is recorded).
    /// </summary>
    private sealed class PresentList : IDisposable
    {
        private const int Allocators = 3;
        private readonly GpuPresenter _presenter;
        private readonly nint[] _allocators = new nint[Allocators];
        private readonly ulong[] _done = new ulong[Allocators];
        private nint _list, _rtvHeap;
        private int _current = -1;
        private bool _recording;

        public PresentList(GpuPresenter presenter)
        {
            _presenter = presenter;
            try
            {
                var device = presenter.Device;
                for (var i = 0; i < Allocators; i++)
                    Com.Check(device.CreateCommandAllocator(D3D12Native.CommandListDirect, out _allocators[i]), "CreateCommandAllocator (presenter)");
                Com.Check(device.CreateCommandList(D3D12Native.CommandListDirect, _allocators[0], 0, Iid.D3D12GraphicsCommandList, out _list), "CreateCommandList (presenter)");
                Com.Check(new D3D12ListRef(_list).Close(), "ID3D12GraphicsCommandList::Close (presenter)");
                D3D12Native.Name(_list, "HandPeg presenter copies");
                Com.Check(device.CreateDescriptorHeap(new DescriptorHeapDesc { Type = D3D12Native.DescriptorHeapRtv, NumDescriptors = 1 }, out _rtvHeap), "CreateDescriptorHeap (presenter RTV)");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>Opens the list on the next allocator (waiting, bounded, for the copy that used it three submissions ago).</summary>
        public D3D12ListRef Begin()
        {
            var list = new D3D12ListRef(_list);
            if (_recording)
            {
                _ = list.Close(); // a recording abandoned by an exception: discarded
                _recording = false;
            }

            _current = (_current + 1) % Allocators;
            if (_done[_current] != 0 && !_presenter.Fence.Wait(_done[_current], 1000))
                throw new GpuException(Com.WaitTimeout, "Waiting for a presenter command allocator");
            var allocator = _allocators[_current];
            Com.Check(((delegate* unmanaged<nint, int>)Com.Table(allocator)[ID3D12CommandAllocatorSlot.Reset])(allocator), "ID3D12CommandAllocator::Reset (presenter)");
            Com.Check(list.Reset(allocator, 0), "ID3D12GraphicsCommandList::Reset (presenter)");
            _recording = true;
            return list;
        }

        /// <summary>The RTV of <paramref name="resource"/> (a BGRA8 back buffer) in the one-entry heap, for a clear recorded right after.</summary>
        public CpuDescriptor Rtv(nint resource)
        {
            var at = new D3D12DescriptorHeapRef(_rtvHeap).CpuStart;
            _presenter.Device.CreateRenderTargetView(resource, null, at);
            return at;
        }

        /// <summary>
        /// Closes the list and runs it after the presenter's queue has waited for <paramref name="output"/> to reach
        /// <paramref name="sequence"/> (the slot's frame is whole; null: no wait); returns the presenter fence value marking the copy done.
        /// </summary>
        public ulong Submit(Dx12Fence? output, ulong sequence)
        {
            var list = _list;
            Com.Check(new D3D12ListRef(list).Close(), "ID3D12GraphicsCommandList::Close (presenter)");
            _recording = false;
            if (output is not null)
                _presenter.WaitForOutput(output, sequence);
            new D3D12QueueRef(_presenter.Queue).ExecuteCommandLists(1, &list);
            var done = _presenter.Signal();
            _done[_current] = done;
            return done;
        }

        public void Dispose()
        {
            // Bounded wait for the last copies; a removed device's work never runs again.
            var last = _done.Max();
            if (last != 0 && _presenter.DevicePointer != 0 && _presenter.Device.GetDeviceRemovedReason() >= 0)
                _ = _presenter.Fence.Wait(last, 1000);
            Com.Release(ref _rtvHeap);
            Com.Release(ref _list);
            for (var i = 0; i < Allocators; i++)
                Com.Release(ref _allocators[i]);
        }
    }
}

/// <summary>
/// The output ring's per-slot fence values (Pass 6.0A4, A10), in the control block's free space 1676..2047 beside the slots' content
/// sequences. The worker signals the generation's shared output fence with its own monotonic count after the lists that drew a slot, writes
/// the value here before OutputSlotGate.PublishWritten, and a reader waits (on the GPU, or bounded on the CPU) for the claimed slot's value:
/// a redraw of a sequence already shown gets a new value, so it never CPU-waits in the worker nor times the worker out.
/// </summary>
public static class OutputSlotFences
{
    /// <summary>The control space the values may use (free before Pass 6.0A4).</summary>
    public const int SpaceStart = 1676, SpaceEnd = 2047;

    /// <summary>Slot 0's offset (8-aligned); slot i is at FirstOffset + 8 i.</summary>
    public const int FirstOffset = 1680;

    /// <summary>The control-block offset of slot <paramref name="slot"/>'s fence value.</summary>
    public static int OffsetOf(int slot) => FirstOffset + 8 * Math.Clamp(slot, 0, CompositorProtocol.OutputRing - 1);

    /// <summary>The fence value the worker signalled after drawing <paramref name="slot"/> (acquire: read after claiming it).</summary>
    public static ulong Read(ref ControlBlock control, int slot) => (ulong)Volatile.Read(ref At(ref control, slot));

    /// <summary>Records <paramref name="slot"/>'s fence value (release: before the slot is published).</summary>
    public static void Write(ref ControlBlock control, int slot, ulong value) => Volatile.Write(ref At(ref control, slot), (long)value);

    private static ref long At(ref ControlBlock control, int slot) =>
        ref System.Runtime.CompilerServices.Unsafe.As<byte, long>(ref System.Runtime.CompilerServices.Unsafe.AddByteOffset(
            ref System.Runtime.CompilerServices.Unsafe.As<ControlBlock, byte>(ref control), (nint)OffsetOf(slot)));
}
