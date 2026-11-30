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

    /// <summary>True once <see cref="Dispose"/> has run.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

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

        // Readback ring
        RingLuma?.Dispose();
        RingChroma?.Dispose();
        (RingLuma, RingChroma, RingPlanes) = (null, null, default);
        Ring?.Dispose();
        (Ring, RingBegun, RingBroken, RingDeferred, RingRedrawDue, RingDeferredConsumed, ReadbackArmed) = (null, 0, false, false, false, 0, 0);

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

        // Cross-adapter intake
        Inbox?.Dispose();
        (Inbox, InboxRetryAt) = (null, 0);

        // Slice-Preview & Scrub Turbo state
        (Slice, SliceAnswered, SliceAskedAt, SliceTakenAt, SliceReady) = (default, true, 0, 0, -1);
        Scrub.Reset();
        (Turbo, KeyframeScrubFrames, OccludedSkips) = (TurboPlan.None, 0, 0);
    }
}
