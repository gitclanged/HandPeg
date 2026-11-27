namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 C: hardware optical flow (D3D12 Video EstimateMotion) for Smooth Slow-Mo and Motion Blur (Wave 1 fills it) -----
// MotionFieldOf (SceneRenderer.cs) asks HardwareFlowOf first and falls back to the shader solve (FlowOf) when it declines: no
// NextGenCapability.EstimateMotion (ID3D12VideoDevice1 motion estimator, NV12 input in its size range), a failure, or a frame pair the
// estimator cannot take. Wave 0 stub: always declines (behaviour unchanged).
internal sealed unsafe partial class SceneRenderer
{
    /// <summary>
    /// The flow from <paramref name="before"/> (null: the frame preceding <paramref name="frame"/> in FlowOf's sense) to
    /// <paramref name="frame"/>: EstimateMotion over 8 x 8 blocks (MotionEstimation), resolved by ResolveMotionVectorHeap and converted
    /// into FlowOf's field convention (texture format, units, sign and <paramref name="gap"/>), so both consumers take either field. Null:
    /// declined.
    /// </summary>
    private GpuTexture? HardwareFlowOf(CachedFrame frame, CachedFrame? before, out double gap)
    {
        gap = 0;
        return null;
    }

    /// <summary>Releases the estimator, its motion vector heaps and resolve targets (fence-deferred): Dispose.</summary>
    private void DisposeMotion()
    {
    }
}
