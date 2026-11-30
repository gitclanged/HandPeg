using System.IO.MemoryMappedFiles;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;
using static HandPegApp.Native.Kernel32;

namespace HandPegApp.Compositor;

/// <summary>
/// Pass 6.1.2C: per-run instance encapsulating all mutable state previously held in ~35 static fields across
/// <see cref="CompositorWorker"/> partials (readback buffers, readback ring, composition swap chain, retired output rings,
/// slice-preview burst state, scrub-turbo state, scopes wake/pipeline warm-up handles, and cross-adapter intake).
/// Owned by <see cref="CompositorWorker"/> for the lifetime of one worker run so restarts and teardown have deterministic,
/// idempotent zero-leak cleanup.
/// </summary>
internal sealed unsafe class CompositorSession : IDisposable
{
    private int _disposed;

    // ----- Core render / wake / exact-frame state (CompositorWorker.cs) -----
    public GpuTexture? P010Picture;
    public bool Held;
    public bool ScopesWanted;
    public Thread? PipelineWarm;
    public EventWaitHandle? ScopesWake;
    public ResourceCache? ExactResources;
    public Action? ExactBeat;
    public int LastGeneration;
    public readonly List<(CompositorWorker.OutputRing Ring, ulong Fence)> RetiredRings = [];

    // ----- Serial readback state (CompositorWorker.cs) -----
    public MemoryMappedFile? ReadbackFile;
    public MemoryMappedViewAccessor? ReadbackView;
    public int ReadbackGeneration = -1;
    public (int Width, int Height) ReadbackSize;
    public nint ReadbackBuffer, ChromaBuffer;
    public PlacedSubresourceFootprint ReadbackFootprint, ChromaFootprint;
    public GpuTexture? Nv12Luma, Nv12Chroma;
    public bool ReadbackIsNv12, ReadbackIsP010;

    // ----- Export readback ring state (CompositorWorker.Readback.cs) -----
    public ReadbackRingEngine? Ring;
    public int RingBegun;
    public bool RingBroken;
    public GpuTexture? RingLuma, RingChroma;
    public (int Width, int Height, ReadbackFormat Format) RingPlanes;
    public bool RingDeferred, RingRedrawDue;
    public long RingDeferredConsumed;
    public ulong ReadbackArmed;

    // ----- Composition swap-chain state (CompositorWorker.Present.cs) -----
    public nint ComposedChain, ComposedSurface;
    public int ComposedGeneration;
    public Dx12Queue? ComposedQueue;
    public (int Width, int Height) ComposedSize;
    public SwapChainColor ComposedColor;
    public bool ComposedTearing, TearingProbed, TearingSupported;
    public readonly GpuTexture?[] ComposedBuffers = new GpuTexture?[8];

    // ----- Slice-Preview burst state (CompositorWorker.SlicePreview.cs) -----
    public SliceBurst Slice;
    public bool SliceAnswered = true;
    public long SliceAskedAt, SliceTakenAt;
    public int SliceReady = -1;

    // ----- Scrub Turbo state (CompositorWorker.Turbo.cs) -----
    public TurboPlan Turbo = TurboPlan.None;
    public readonly ScrubTurboState Scrub = new();
    public long KeyframeScrubFrames, OccludedSkips;

    // ----- Cross-adapter intake state (CompositorWorker.CrossAdapter.cs) -----
    public CompositorWorker.CrossAdapterInbox? Inbox;
    public long InboxRetryAt;

    /// <summary>
    /// v6.1.0 audit: the run's decoder pool, registered by CompositorWorker as it is made. FrameCache's cross-adapter uploader copies adopted
    /// frames out of the <see cref="Inbox"/>'s shared heaps and buffers on its own copy queue, so <see cref="TeardownDecodersAndInbox"/>
    /// disposes the pool (which drains that queue) before the inbox releases them.
    /// </summary>
    public DecoderPool? Decoders;

    // ----- Teardown verdict and quarantine (v6.1.0 audit) -----

    /// <summary>
    /// v6.1.0 audit: false once CompositorWorker's teardown drain (every queue idle, bounded) timed out on a live device. What the GPU may
    /// still touch is then quarantined rather than freed (<see cref="TeardownRing"/>, <see cref="TeardownDecodersAndInbox"/>).
    /// </summary>
    public bool GpuDrained = true;

    // Teardown objects the GPU may still touch (a readback ring whose copies had not landed when the drain timed out, its source planes, an
    // inbox whose decoders did not stop): kept referenced for the process's life, never freed under a live or hung GPU (the exit reclaims them).
    private static readonly List<object> Quarantined = [];

    /// <summary>v6.1.0 audit: readback rings, ring planes and inboxes teardown quarantined in this process (diagnostics and goldens).</summary>
    internal static int QuarantinedCount
    {
        get
        {
            lock (Quarantined)
                return Quarantined.Count;
        }
    }

    /// <summary>v6.1.0 audit: true when teardown must quarantine a readback ring: a slot still filling and the GPU drain did not finish. Pure; goldens.</summary>
    internal static bool QuarantinesRing(int filling, bool drained) => filling != 0 && !drained;

    /// <summary>True once <see cref="Dispose"/> has run.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// v6.1.0 audit: the export readback ring and its planes at teardown, before the GPU goes. Disposed (the ring's buffers fence-retired on the
    /// still-live device) when no slot is filling or <see cref="GpuDrained"/> confirmed every queue idle (a slot recorded but never submitted
    /// is then never run); a ring still filling after a timed-out drain is quarantined with its planes, never freed under a live or hung GPU.
    /// False when it was quarantined. Idempotent.
    /// </summary>
    public bool TeardownRing()
    {
        var (ring, luma, chroma) = (Ring, RingLuma, RingChroma);
        (Ring, RingLuma, RingChroma, RingPlanes) = (null, null, null, default);
        (RingBegun, RingBroken, RingDeferred, RingRedrawDue, RingDeferredConsumed, ReadbackArmed) = (0, false, false, false, 0, 0);
        if (ring is null || !QuarantinesRing(ring.Filling, GpuDrained))
        {
            luma?.Dispose();
            chroma?.Dispose();
            ring?.Dispose();
            return true;
        }

        var filling = ring.Filling;
        lock (Quarantined)
        {
            Quarantined.Add(ring);
            if (luma is not null)
                Quarantined.Add(luma);
            if (chroma is not null)
                Quarantined.Add(chroma);
        }

        AppLog.Write($"Compositor session: readback ring quarantined at teardown (slots 0x{filling:X} still filling after the GPU drain timed out); the process's exit reclaims it.");
        return false;
    }

    /// <summary>
    /// v6.1.0 audit: disposes <see cref="Decoders"/>, then the cross-adapter <see cref="Inbox"/>. DecoderPool.Dispose drains FrameCache's
    /// cross-adapter uploader (FrameUploader waits its copy queue idle) before the inbox releases the shared heaps and buffers those copies
    /// read; a pool whose lanes or disposer did not stop keeps its cache and uploader, and a timed-out GPU drain leaves that queue unconfirmed,
    /// so the inbox is then quarantined instead. True when the decoders stopped cleanly. Idempotent.
    /// </summary>
    public bool TeardownDecodersAndInbox()
    {
        var stopped = true;
        if (Decoders is { } decoders)
        {
            Decoders = null;
            decoders.Dispose();
            stopped = decoders.DisposedCleanly;
        }

        var inbox = Inbox;
        (Inbox, InboxRetryAt) = (null, 0);
        if (inbox is null)
            return stopped;
        if (stopped && GpuDrained)
        {
            inbox.Dispose();
            return stopped;
        }

        lock (Quarantined)
            Quarantined.Add(inbox);
        AppLog.Write($"Compositor session: cross-adapter inbox quarantined at teardown ({(stopped ? "the GPU drain timed out" : "the decoders did not stop")}: a cross-adapter copy may still read its shared buffers); the process's exit reclaims it.");
        return stopped;
    }

    /// <summary>Deterministically releases every owned GPU, memory-mapped, swap-chain, and cross-adapter resource (idempotent).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Volatile.Write(ref ScopesWake, null);
        Volatile.Write(ref ScopesWanted, false);
        Held = false;
        ExactResources = null;
        ExactBeat = null;

        if (PipelineWarm is { } warm)
        {
            _ = ThreadStop.Join(warm, 5000, "Compositor session");
            PipelineWarm = null;
        }

        P010Picture?.Dispose();
        P010Picture = null;

        // Serial readback handles and textures
        ReadbackView?.Dispose();
        ReadbackFile?.Dispose();
        (ReadbackView, ReadbackFile, ReadbackGeneration, ReadbackSize) = (null, null, -1, default);
        Com.Release(ref ReadbackBuffer);
        Com.Release(ref ChromaBuffer);
        Nv12Luma?.Dispose();
        Nv12Chroma?.Dispose();
        (Nv12Luma, Nv12Chroma, ReadbackIsNv12, ReadbackIsP010) = (null, null, false, false);

        // Readback ring and its planes (v6.1.0 audit: CompositorWorker tears it down before the GPU; one still filling here after a timed-out
        // drain is quarantined, never freed under a live or hung GPU)
        _ = TeardownRing();

        // Composition swap chain and surface handle
        if (ComposedChain != 0)
        {
            _ = ComposedQueue?.WaitIdle(2000);
            for (var i = 0; i < ComposedBuffers.Length; i++)
            {
                ComposedBuffers[i]?.Dispose();
                ComposedBuffers[i] = null;
            }

            Com.Release(ref ComposedChain);
        }
        else
        {
            for (var i = 0; i < ComposedBuffers.Length; i++)
            {
                ComposedBuffers[i]?.Dispose();
                ComposedBuffers[i] = null;
            }
        }

        if (ComposedSurface != 0)
        {
            _ = CloseHandle(ComposedSurface);
            ComposedSurface = 0;
        }

        (ComposedQueue, ComposedSize, ComposedColor, ComposedGeneration, ComposedTearing) = (null, default, default, 0, false);

        // Retired output rings
        for (var i = RetiredRings.Count - 1; i >= 0; i--)
            RetiredRings[i].Ring.Dispose();
        RetiredRings.Clear();

        // Cross-adapter intake (v6.1.0 audit: after the decoders, whose cross-adapter uploader copies out of the inbox's shared buffers)
        _ = TeardownDecodersAndInbox();

        // Slice-Preview & Scrub Turbo state
        (Slice, SliceAnswered, SliceAskedAt, SliceTakenAt, SliceReady) = (default, true, 0, 0, -1);
        Scrub.Reset();
        (Turbo, KeyframeScrubFrames, OccludedSkips) = (TurboPlan.None, 0, 0);
    }
}
