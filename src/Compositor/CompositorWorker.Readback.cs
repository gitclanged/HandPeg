using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 B4: the export readback ring (ReadbackRing.cs; Wave 1 fills these seams) -----
// RenderScene hands a readback frame to ReadBackRing, which records the GPU copy into the next ring slot (Direct: a buffer placed in the
// heap ID3D12Device3::OpenExistingHeapFromFileMapping opened from the client's section; Packed: a READBACK buffer) and returns without a
// GPU drain. The loop's DrainReadbacks publishes each slot whose copy fence passed (ReadbackRingControl.Publish), polling at
// ReadbackPollMs while ReadbacksInFlight; teardown drains with a bounded wait. Wave 0: ReadBackRing is the serial ReadBack (unchanged).
public static unsafe partial class CompositorWorker
{
    /// <summary>The loop's wait while a readback copy is in flight, ms.</summary>
    internal const int ReadbackPollMs = 1;

    /// <summary>True while a ring slot's copy is submitted but not yet published.</summary>
    private static bool ReadbacksInFlight => false;

    /// <summary>The readback of the frame just drawn into <paramref name="output"/> (FlagReadback); see ReadBack for the arguments.</summary>
    private static void ReadBackRing(CompositorSharedMemory shared, GpuDevice gpu, SceneRenderer renderer, GpuTexture output, int width, int height, long sequence,
        bool nv12, GpuTexture? p010Picture) =>
        ReadBack(shared, gpu, renderer, output, width, height, sequence, nv12, p010Picture);

    /// <summary>
    /// Publishes every ring slot whose copy fence has passed, oldest first; <paramref name="wait"/>: waits (bounded, heartbeat kept) for
    /// the rest too (teardown, a new section generation).
    /// </summary>
    private static void DrainReadbacks(CompositorSharedMemory shared, GpuDevice? gpu, bool wait)
    {
    }
}
