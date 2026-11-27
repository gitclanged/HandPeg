using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 C: worker-owned DirectComposition presentation, fullscreen VRR and HDR output (PresentContract.cs; Wave 1 fills these) -----
// The editor publishes a composition surface handle (NextGenControl.PresentSurface*); the worker binds a flip-model swap chain to it
// (IDXGIFactoryMedia::CreateSwapChainForCompositionSurfaceHandle, PresentPolicy.SwapChainFlags), picks its color (PresentPolicy.ColorFor,
// SetColorSpace1) and presents each player frame (PresentPolicy.PresentArgs: tearing at content rate in fullscreen VRR). No handle, no
// capability or a failure (PresentFailures): the editor-side present path shows the output slot (kept as the fallback). Wave 0 stubs.
public static unsafe partial class CompositorWorker
{
    /// <summary>
    /// Presents the player frame just published in <paramref name="output"/> on the worker's composition swap chain, binding (or
    /// rebinding) it to the editor's newest surface generation first. False: nothing presented (no surface, unsupported or failed).
    /// </summary>
    private static bool PresentDirect(CompositorSharedMemory shared, GpuDevice gpu, SceneRenderer renderer, GpuTexture output, int width, int height) => false;

    /// <summary>
    /// The next frame's output transform: a player frame takes its bound swap chain's (OutputTransforms.ForDisplay), a P010 export the
    /// project's ColorSpace (OutputTransforms.ForExport), everything else SDR.
    /// </summary>
    private static OutputTarget OutputTargetFor(CompositorSharedMemory shared, int slot) => OutputTarget.Sdr;

    /// <summary>
    /// After Frame 1 (Law 1): probes composition swap chains, tearing, scRGB / HDR10 and the video motion estimator (light checks only:
    /// no swap chain or estimator is made here). The decode lanes publish their own bits.
    /// </summary>
    private static NextGenCapability ProbePresent(GpuDevice gpu) => NextGenCapability.None;

    /// <summary>Releases the swap chain and its surface handle (teardown, device loss).</summary>
    private static void DisposePresent()
    {
    }
}
