using HandPegApp.Compositor.Dx12;
using HandPegApp.Services;

namespace HandPegApp.Compositor.Dxr;

/// <summary>Where the raytraced effects run on a device, and why (a pill and a log line).</summary>
/// <param name="Tier">The rung: <see cref="GpuRenderTier.Unknown"/> draws the clip without raytraced lighting.</param>
/// <param name="Kernel">The DXIL that runs it: a compute entry, or the DXR 1.2 library.</param>
/// <param name="OpacityMicromaps">Alpha-masked planes carry 4-state OMMs (DXR 1.2).</param>
/// <param name="Reorders">The device really regroups threads at MaybeReorderThread (D3D12 OPTIONS22).</param>
internal sealed record DxrTierChoice(GpuRenderTier Tier, string Kernel, bool OpacityMicromaps, bool Reorders, string Why)
{
    public static DxrTierChoice Off(string why) => new(GpuRenderTier.Unknown, "", false, false, why);

    public string Label => GpuRenderTiers.Label(Tier);
}

/// <summary>
/// The 3-tier ladder for the raytraced 2.5D effects (Pass 6.0A, lane L4) on top of Dx12Capabilities.Tier and the user's request
/// (FrameSceneHeader.RaytracingRequest, GpuRenderTiers.Effective):
/// <code>
///   DXR 1.2   tier 1.2 + SM 6.9: DxrSer's pipeline, HitObject + MaybeReorderThread, OMMs on alpha-masked planes
///   DXR 1.1   tier 1.1 + SM 6.5: CSDxrRayQuery, inline RayQuery over the pass's TLAS, alpha tested in the Proceed loop
///   Compute   any bindless D3D12 device: CSDxrCompute, each plane met analytically (exact for parallelograms)
/// </code>
/// D3D12 WARP and ARM64 Adreno take the compute rung whatever they report: WARP's DXR is a software traversal slower than the analytic
/// planes, and Adreno's tile-based UMA keeps its bandwidth for the composite. A rung whose DXIL the build lacks steps down.
/// </summary>
internal static class DxrTiers
{
    public const string ComputeKernel = "CSDxrCompute", RayQueryKernel = "CSDxrRayQuery", SerLibrary = "LibDxrSer", OmmBaker = "CSDxrBakeOmm";

    /// <summary>The rung for <paramref name="caps"/> under <paramref name="request"/> (GpuRenderTiers.Request*).</summary>
    /// <remarks><paramref name="demoteSoftware"/> false keeps WARP and Adreno on what they report (the self-test's A/B of their DXR 1.1).</remarks>
    public static DxrTierChoice Choose(Dx12Capabilities caps, int request = GpuRenderTiers.RequestAuto, Func<string, bool>? has = null, bool demoteSoftware = true)
    {
        has ??= DxilLibrary.Has;
        if (caps.FeatureLevel == 0)
            return DxrTierChoice.Off("no D3D12 device");
        if (!caps.Bindless)
            return DxrTierChoice.Off("no bindless Shader Model 6.6");

        var device = caps.Tier;
        var why = device switch
        {
            GpuRenderTier.Dxr12 => "DXR 1.2: OMM and SER",
            GpuRenderTier.RayQuery => "DXR 1.1: inline RayQuery",
            _ => caps.RaytracingTier == 0 ? "no DXR: compute planes" : "DXR 1.0 only: compute planes",
        };
        if (demoteSoftware && caps.IsWarp && device > GpuRenderTier.Compute)
            (device, why) = (GpuRenderTier.Compute, "WARP: analytic planes beat software DXR");
        else if (demoteSoftware && caps.IsArm64Adreno && device > GpuRenderTier.Compute)
            (device, why) = (GpuRenderTier.Compute, "Adreno: tile-based UMA keeps compute");

        var tier = GpuRenderTiers.Effective(device, request);
        if (tier == GpuRenderTier.Unknown)
            return DxrTierChoice.Off(request == GpuRenderTiers.RequestOff ? "raytracing off" : why);
        if (tier < device)
            why = request == GpuRenderTiers.RequestComputeOnly ? "held to compute" : "held to DXR 1.1";

        if (tier == GpuRenderTier.Dxr12 && !has(SerLibrary))
            (tier, why) = (GpuRenderTier.RayQuery, "no DXR 1.2 library: DXR 1.1");
        if (tier == GpuRenderTier.RayQuery && !has(RayQueryKernel))
            (tier, why) = (GpuRenderTier.Compute, "no RayQuery kernel: compute");
        if (tier == GpuRenderTier.Compute && !has(ComputeKernel))
            return DxrTierChoice.Off("no compute kernel in this build");

        return tier switch
        {
            GpuRenderTier.Dxr12 => new DxrTierChoice(tier, SerLibrary, true, caps.SerReorders, why),
            GpuRenderTier.RayQuery => new DxrTierChoice(tier, RayQueryKernel, false, false, why),
            _ => new DxrTierChoice(tier, ComputeKernel, false, false, why),
        };
    }

    /// <summary>Most samples a card may ask (its EffectRegistry.Dxr slider's top): 96 for Volumetric Light's shafts, 64 for the others.</summary>
    public static int MostSamples(DxrEffectKind kind) => kind == DxrEffectKind.Volume ? 96 : 64;

    /// <summary>
    /// The samples an effect takes: what the card asks (1 to 64; 96 for volumetric light), halved on a software or unified-memory device (WARP, Adreno, integrated
    /// graphics) whatever its rung, so Law 3's frame budget holds and every rung of one device draws the same pattern; never fewer than 1
    /// (4 for a soft shadow's penumbra); none when the effects are off.
    /// </summary>
    public static int Samples(DxrEffectKind kind, int asked, DxrTierChoice choice, Dx12Capabilities caps)
    {
        if (choice.Tier == GpuRenderTier.Unknown)
            return 0;
        var samples = Math.Clamp(asked, 1, MostSamples(kind));
        if (caps.IsWarp || caps.IsArm64Adreno || caps.UnifiedMemory)
            samples = Math.Max(samples / 2, 1);
        return kind == DxrEffectKind.Shadow ? Math.Max(samples, Math.Min(4, Math.Clamp(asked, 1, 64))) : samples;
    }
}
