using HandPegApp.Models.Effects;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 B2: the 6.0A fused kernels in the live frame graph (seams called by SceneRenderer.cs; Wave 1 fills them) -----
// Each seam is asked only for kernels in Fused (FusedKernels). Declining (false / null) leaves the work texture untouched and the ported
// passes draw, so every kernel keeps the old path as its fallback; gpu-scene-differential draws both (HANDPEG_FUSED_KERNELS) for parity.
// Wave 0 stubs: every seam declines (behaviour unchanged).
internal sealed unsafe partial class SceneRenderer
{
    /// <summary>
    /// Zones 1-3: the run of look packets at <paramref name="start"/> of <paramref name="effects"/> (LookFusion.Plan) as one CSLook dispatch
    /// (Dx12Passes.Look) into a new work texture returned in <paramref name="work"/> (the old one returned to the pool). True with
    /// <paramref name="consumed"/> packets replaced; false: declined, <paramref name="work"/> untouched.
    /// </summary>
    private bool TryFusedLook(in GpuLayerDescriptor layer, ReadOnlySpan<GpuEffectPacket> effects, int start, ref GpuTexture work, out int consumed)
    {
        consumed = 0;
        return false;
    }

    /// <summary>
    /// Zones 1-3: Box Blur, Sharpen and Corner Feather (FusedKernel.Spatial: Dx12Passes.Blur / Sharpen / CornerFeather) and Halation Glow
    /// (FusedKernel.SpdGlow: Dx12Passes.Glow over a Dx12Pyramid) with RunEffect's parameter semantics; null: declined.
    /// </summary>
    private GpuTexture? FusedEffect(in GpuLayerDescriptor layer, GpuEffectPacket packet, GpuEffectPacket second, GpuTexture work) => null;

    /// <summary>
    /// Zone 4: a normal-blend composite of <paramref name="work"/> at <paramref name="box"/> (axis-aligned: no rotation or tilt, no wipe)
    /// over its covered tiles only (TileCull / Dx12SparseOver.Composite) with <paramref name="constants"/>' opacity and dissolve; false:
    /// declined, and PSComposite draws.
    /// </summary>
    private bool TrySparseOver(in GpuLayerDescriptor layer, GpuTexture work, (float X, float Y, float W, float H) box, float rotation, ref PassConstants constants) => false;

    /// <summary>Releases the fused kernels' idle textures and buffers (pyramids, tile lists): ReleaseIdleTextures.</summary>
    private void ReleaseFused()
    {
    }

    /// <summary>Releases everything the fused kernels hold (fence-deferred): Dispose.</summary>
    private void DisposeFused()
    {
    }
}
