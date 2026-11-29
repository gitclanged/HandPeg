using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 B4: the export readback ring (ReadbackRing.cs, ReadbackRingEngine.cs) -----
// RenderScene hands a readback frame to ReadBackRing. A FlagReadbackRing frame claims the next ring slot (ReadbackRingControl.TryClaim),
// records its GPU copy (Direct: a buffer placed in the heap ID3D12Device3::OpenExistingHeapFromFileMapping opened from the client's
// section; Packed: a READBACK buffer), submits and returns without a GPU drain. The loop's DrainReadbacks publishes each slot whose copy
// fence passed (ReadbackRingControl.Publish), polling at ReadbackPollMs while ReadbacksInFlight; teardown drains with a bounded wait.
// Backpressure (both slots unacknowledged) defers the frame: the scene is drawn again once the client acknowledges one, never a wait.
// What the ring declines (unflagged, too large, no section, a failure) goes to the serial ReadBack, at the section's start over slot 0:
// only once no ring frame is outstanding there (else deferred too), and with the generation's stride cleared, so the client stops
// keeping two frames in flight.
public static unsafe partial class CompositorWorker
{
    /// <summary>The loop's wait while a readback copy is in flight, ms.</summary>
    internal const int ReadbackPollMs = 1;

    // The ring (bound to the client's section generation on its first ring frame), the generation whose control words it began, the NV12 /
    // P010 planes its conversions draw into, and a deferred frame (the acknowledgment watermark it waits to see move).
    private static ReadbackRingEngine? _ring;
    private static int _ringBegun;
    private static bool _ringBroken;
    private static GpuTexture? _ringLuma, _ringChroma;
    private static (int Width, int Height, ReadbackFormat Format) _ringPlanes;
    private static bool _ringDeferred, _ringRedrawDue;
    private static long _ringDeferredConsumed;

    /// <summary>True while a ring slot's copy is submitted but not yet published, or a ring frame waits for an acknowledgment.</summary>
    private static bool ReadbacksInFlight => _ring is { Filling: not 0 } || _ringDeferred;

    /// <summary>The loop's wait while an armed ring copy is in flight (ReadbackLanded wakes it as the copy lands), ms at most.</summary>
    internal const int ReadbackArmedMs = 16;

    // Perf sweep (6.0): set by the graphics fence as the oldest ring copy lands (ArmReadbackWake), so the loop wakes then, not on the system
    // timer tick (~15.6 ms: the worker never raises the timer rate) that the 1 ms poll rounds up to on every export frame. Never disposed:
    // dxgkrnl may still hold a registration for it when the worker exits. A late registration's wake is spurious and costs one quiet turn.
    private static readonly AutoResetEvent ReadbackLanded = new(false);
    private static ulong _readbackArmed;

    /// <summary>
    /// Registers <see cref="ReadbackLanded"/> for the oldest submitted ring copy's fence value (once per value: a registration stands until
    /// the value comes); false when none flies or the registration failed (the loop then polls at <see cref="ReadbackPollMs"/>).
    /// </summary>
    private static bool ArmReadbackWake(GpuDevice gpu)
    {
        if (_ring is not { } engine || gpu.D3D12 is not { } d3d12 || engine.OldestPendingFence is not (not 0 and var fence))
            return false;
        if (fence == _readbackArmed)
            return true;
        if (new D3D12FenceRef(d3d12.Graphics.Fence.Pointer).SetEventOnCompletion(fence, ReadbackLanded.SafeWaitHandle.DangerousGetHandle()) < 0)
        {
            _readbackArmed = 0;
            return false;
        }

        _readbackArmed = fence;
        return true;
    }

    /// <summary>
    /// The loop's wait while readbacks are in flight: the others' (<paramref name="others"/>) up to <see cref="ReadbackArmedMs"/> once the
    /// oldest copy's landing is armed (<paramref name="armed"/>), else the <see cref="ReadbackPollMs"/> poll (a deferred frame waits for the
    /// client, which no fence announces). Pure; goldens.
    /// </summary>
    internal static int ReadbackWaitMs(bool deferred, bool armed, int others) => !deferred && armed ? Math.Min(others, ReadbackArmedMs) : ReadbackPollMs;

    /// <summary>
    /// The readback of the frame just drawn into <paramref name="output"/> (FlagReadback; see ReadBack for the arguments) through the ring
    /// when <paramref name="ring"/> (FlagReadbackRing). True: taken (recorded and submitted, or deferred to a later turn); false: the serial
    /// ReadBack reads it.
    /// </summary>
    private static bool ReadBackRing(CompositorSharedMemory shared, GpuDevice gpu, SceneRenderer renderer, GpuTexture output, int width, int height, long sequence,
        bool nv12, GpuTexture? p010Picture, bool ring)
    {
        ref var control = ref shared.Control;
        _ringDeferred = false;
        var format = p010Picture is not null ? ReadbackFormat.P010 : nv12 ? ReadbackFormat.Nv12 : ReadbackFormat.Bgra8;
        if (!ring || _ringBroken || gpu.D3D12 is null || !AdoptRing(shared, gpu))
            return Decline(ref control);
        var engine = _ring!;
        var layout = ReadbackRingLayout.Of(width, height, format, engine.Delivery);
        switch (ReadbackRingControl.TryClaim(ref control, layout, engine.Filling, out var slot))
        {
            case ReadbackClaim.DoesNotFit:
                return Decline(ref control);
            case ReadbackClaim.Backpressure:
                Defer(ref control);
                return true;
        }

        try
        {
            var list = GpuFrame.List(gpu);
            var (first, second) = (output, (GpuTexture?)null);
            if (format != ReadbackFormat.Bgra8)
            {
                RingPlanes(gpu, width, height, format);
                if (p010Picture is not null)
                    renderer.ToP010(p010Picture, _ringLuma!, _ringChroma!);
                else
                    renderer.ToNv12(output, _ringLuma!, _ringChroma!);
                (first, second) = (_ringLuma!, _ringChroma);
            }

            engine.Record(list, slot, layout, sequence, first, second);
            Settle(gpu, output);
            engine.Submitted(GpuFrame.Submit(gpu));
            return true;
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            // The claimed slot stays retracted (sequence 0, not filling): nothing of it is published.
            AppLog.Write("Compositor worker: readback ring (the serial readback takes over)", ex);
            _ringBroken = true;
            return Decline(ref control);
        }
    }

    /// <summary>
    /// Publishes every ring slot whose copy fence has passed, oldest first; <paramref name="wait"/>: waits (bounded, 2 s a slot) for the rest
    /// too (teardown).
    /// </summary>
    private static void DrainReadbacks(CompositorSharedMemory shared, GpuDevice? gpu, bool wait)
    {
        if (_ring is not { } engine || gpu?.D3D12 is null)
            return;
        ref var control = ref shared.Control;
        if (_ringDeferred && ReadbackRingControl.ConsumedThrough(ref control) != _ringDeferredConsumed)
            (_ringDeferred, _ringRedrawDue) = (false, true);
        if (engine.Filling == 0)
            return;

        // Copies into a section the client has since replaced land unpublished (it acknowledged what it awaited before replacing it).
        var current = Volatile.Read(ref control.ReadbackGeneration) == engine.Generation;
        var published = false;
        try
        {
            while (engine.TryLanded(wait, out var slot, out var layout, out var sequence))
                published |= current && ReadbackRingControl.Publish(ref control, slot, layout, sequence);
        }
        catch (GpuException ex) when (wait)
        {
            AppLog.Write("Compositor worker: readback ring drain at teardown", ex);
        }

        if (published)
            engine.Announce();
    }

    /// <summary>True once (then false) when a deferred ring frame's scene is to be drawn again.</summary>
    private static bool TakeReadbackRedraw()
    {
        var due = _ringRedrawDue;
        _ringRedrawDue = false;
        return due;
    }

    // Binds the ring to the client's current section generation (copies into the previous one dropped first) and, once per generation,
    // begins its control words: the stride latched (0 where the ring cannot bind) and the direct path's capability published.
    private static bool AdoptRing(CompositorSharedMemory shared, GpuDevice gpu)
    {
        ref var control = ref shared.Control;
        var generation = Volatile.Read(ref control.ReadbackGeneration);
        var capacity = Volatile.Read(ref control.ReadbackCapacity);
        if (Volatile.Read(ref control.ReadbackGeneration) != generation)
            return false; // the client is replacing its section: this frame goes serially, the next one binds
        _ring ??= new ReadbackRingEngine(gpu);
        if (generation != _ring.Generation)
        {
            while (_ring.TryLanded(wait: true, out _, out _, out _))
            {
            }
        }

        var bound = _ring.Adopt(shared, generation, capacity);
        if (generation != _ringBegun)
        {
            ReadbackRingControl.BeginGeneration(ref control, bound ? capacity : 0);
            _ringBegun = generation;
            if (bound && _ring.Delivery == ReadbackDelivery.Direct)
                NextGenControl.Publish(ref control, NextGenGates.Mask(NextGenCapability.HeapFromFileMapping));
        }

        return bound && ReadbackRingControl.Stride(ref control) > 0;
    }

    // A frame the ring does not take is read back serially over slot 0: deferred while a ring frame is outstanding there (in flight, or
    // published and unacknowledged), else the generation's stride is cleared first (the client then keeps one frame in flight).
    private static bool Decline(ref ControlBlock control)
    {
        if (_ring is not { } engine || ReadbackRingControl.Stride(ref control) <= 0)
            return false;
        if (engine.Filling != 0 || Outstanding(ref control))
        {
            Defer(ref control);
            return true;
        }

        ReadbackRingControl.BeginGeneration(ref control, 0);
        return false;
    }

    private static bool Outstanding(ref ControlBlock control)
    {
        var consumed = ReadbackRingControl.ConsumedThrough(ref control);
        for (var slot = 0; slot < ReadbackRingLayout.Depth; slot++)
        {
            if (ReadbackRingControl.Sequence(ref control, slot) > consumed)
                return true;
        }

        return false;
    }

    private static void Defer(ref ControlBlock control) => (_ringDeferred, _ringDeferredConsumed) = (true, ReadbackRingControl.ConsumedThrough(ref control));

    // The ring's NV12 / P010 conversion planes at the frame's size (reused frame to frame: the queue runs a slot's copy before the next
    // conversion draws into them).
    private static void RingPlanes(GpuDevice gpu, int width, int height, ReadbackFormat format)
    {
        if (_ringLuma is not null && _ringChroma is not null && _ringPlanes == (width, height, format))
            return;
        GpuFrame.Retire(gpu, _ringLuma);
        GpuFrame.Retire(gpu, _ringChroma);
        var p010 = format == ReadbackFormat.P010;
        _ringLuma = gpu.CreateTexture(width, height, p010 ? DxgiFormat.R16Unorm : DxgiFormat.R8Unorm, renderTarget: true);
        _ringChroma = gpu.CreateTexture((width + 1) / 2, (height + 1) / 2, p010 ? DxgiFormat.R16G16Unorm : DxgiFormat.R8G8Unorm, renderTarget: true);
        _ringPlanes = (width, height, format);
    }

    // The ring's planes (fence-deferred) with the serial readback's; the ring itself once no copy is in flight (teardown drained it).
    private static void ReleaseRing(GpuDevice? gpu)
    {
        if (gpu is not null)
        {
            GpuFrame.Retire(gpu, _ringLuma);
            GpuFrame.Retire(gpu, _ringChroma);
        }
        else
        {
            _ringLuma?.Dispose();
            _ringChroma?.Dispose();
        }

        (_ringLuma, _ringChroma, _ringPlanes) = (null, null, default);
        if (_ring is { Filling: 0 } engine && !_ringDeferred)
        {
            engine.Dispose();
            _ring = null;
            _readbackArmed = 0; // a later ring arms afresh (fence values only grow, but nothing is assumed of a new one)
        }
    }
}
