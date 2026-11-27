using HandPegApp.Compositor.Dx12;
using HandPegApp.Models.Effects;

namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 B2 (W0 contract): the 6.0A fused kernels in the live frame graph -----
//
// SceneRenderer asks each seam (SceneRenderer.Fused.cs) only for the kernels in its Fused set; a seam that declines leaves the work texture
// as it was and the ported Shader Model 5 passes draw, so every kernel has the old path as its fallback. The worker's set comes from the
// device (bindless Shader Model 6.6; SparseOver also needs typed RGBA16F UAV loads), narrowed by HANDPEG_FUSED_KERNELS, which a golden sets
// on its worker to draw the same scene both ways (gpu-scene-differential parity).

/// <summary>Which 6.0A fused kernels the live frame graph may use.</summary>
[Flags]
internal enum FusedKernel
{
    None = 0,

    /// <summary>A run of Grade / LUT / Curve / Key / Vignette packets as one CSLook dispatch (Look.hlsl; LookFusion.Plan).</summary>
    Look = 0x1,

    /// <summary>Box Blur, Sharpen and Corner Feather through the groupshared Spatial kernels (Spatial.hlsl).</summary>
    Spatial = 0x2,

    /// <summary>Halation Glow over the single-pass downsampler pyramid (Spd.hlsl, Dx12Passes.Glow).</summary>
    SpdGlow = 0x4,

    /// <summary>Zone 4 normal-blend composites of axis-aligned layers over their covered tiles only (TileCull.hlsl, Dx12SparseOver).</summary>
    SparseOver = 0x8,

    All = Look | Spatial | SpdGlow | SparseOver,
}

internal static class FusedKernels
{
    /// <summary>The worker's override: unset or "all" every kernel, "0" / "none" / "off" none, or a comma list of look, spatial, glow, sparse.</summary>
    public const string Variable = "HANDPEG_FUSED_KERNELS";

    /// <summary>The kernels a renderer on <paramref name="gpu"/> uses: those the device runs, narrowed by <paramref name="asked"/> (Variable's value).</summary>
    public static FusedKernel Resolve(Dx12Device? gpu, string? asked)
    {
        if (gpu is null || !Dx12Passes.Supported(gpu))
            return FusedKernel.None;
        var runs = FusedKernel.Look | FusedKernel.Spatial | FusedKernel.SpdGlow | (Dx12Passes.TypedUavLoads(gpu) ? FusedKernel.SparseOver : FusedKernel.None);
        var set = runs & Parse(asked);

        // SPD Halation Glow is another filter than the ported Kawase glow (no pixel parity), and the groupshared Spatial kernels lose to the
        // ported separable passes on tile-based GPUs (compositor-parity's 0.5 ms pass budget: Sharpen 3.5 ms on Adreno): both are drawn only
        // where the list names them.
        const FusedKernel optIn = FusedKernel.SpdGlow | FusedKernel.Spatial;
        return (set & ~optIn) | (set & optIn & Named(asked));
    }

    // The kernels the comma list names itself (none for "all", unset or "on").
    private static FusedKernel Named(string? asked)
    {
        var text = asked?.Trim() ?? "";
        return text.Length > 0 && !text.Equals("all", StringComparison.OrdinalIgnoreCase) && text != "1" && !text.Equals("on", StringComparison.OrdinalIgnoreCase)
            ? Parse(text) : FusedKernel.None;
    }

    /// <summary>Variable's value as a kernel set (unknown names are ignored).</summary>
    public static FusedKernel Parse(string? asked)
    {
        var text = asked?.Trim() ?? "";
        if (text.Length == 0 || text.Equals("all", StringComparison.OrdinalIgnoreCase) || text == "1" || text.Equals("on", StringComparison.OrdinalIgnoreCase))
            return FusedKernel.All;
        if (text == "0" || text.Equals("none", StringComparison.OrdinalIgnoreCase) || text.Equals("off", StringComparison.OrdinalIgnoreCase))
            return FusedKernel.None;
        var set = FusedKernel.None;
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            set |= part.ToLowerInvariant() switch
            {
                "look" => FusedKernel.Look,
                "spatial" => FusedKernel.Spatial,
                "glow" or "spd" => FusedKernel.SpdGlow,
                "sparse" or "sparseover" or "tilecull" => FusedKernel.SparseOver,
                _ => FusedKernel.None,
            };
        }

        return set;
    }

    /// <summary>The capability bits of a kernel set (NextGenControl.Capabilities).</summary>
    public static NextGenCapability Capabilities(FusedKernel set) =>
        ((set & FusedKernel.Look) != 0 ? NextGenCapability.FusedLook : NextGenCapability.None)
        | ((set & FusedKernel.Spatial) != 0 ? NextGenCapability.FusedSpatial : NextGenCapability.None)
        | ((set & FusedKernel.SpdGlow) != 0 ? NextGenCapability.FusedSpdGlow : NextGenCapability.None)
        | ((set & FusedKernel.SparseOver) != 0 ? NextGenCapability.FusedSparseOver : NextGenCapability.None);
}

/// <summary>
/// Which consecutive effect packets one CSLook dispatch replaces. The kernel's stages run in a fixed order, the key measured on the clean
/// graded source (Pass 6.0A5 Look.hlsl fix) before vignette and grain darken it: Grade, LUT, Curve, Key, Vignette. A run is the packets
/// from a start whose stages follow that order, each stage once, at least <see cref="MinRun"/> of them; a packet out of order, repeated or
/// not fusable ends it, so fusing never reorders a user's stack.
/// </summary>
internal static class LookFusion
{
    /// <summary>A lone stage keeps its ported pass (one dispatch either way).</summary>
    public const int MinRun = 2;

    private static readonly LookStage[] Order = [LookStage.Grade, LookStage.Lut, LookStage.Curve, LookStage.Key, LookStage.Vignette];

    /// <summary>The kernel stage <paramref name="packet"/> maps to (None: not fusable). A key with despill, choke or smooth keeps its passes.</summary>
    public static LookStage StageOf(in GpuEffectPacket packet) => packet.Slot switch
    {
        GpuShaderSlot.ColorGrade => LookStage.Grade,
        GpuShaderSlot.Lut3D => LookStage.Lut,
        GpuShaderSlot.ToneCurve => LookStage.Curve,
        GpuShaderSlot.Vignette when packet.P0 >= 0.005f => LookStage.Vignette,
        GpuShaderSlot.ChromaKey when packet.P5 <= 0.001f && MathF.Abs(packet.P6) < 0.5f && packet.P7 < 0.5f => LookStage.Key,
        _ => LookStage.None,
    };

    /// <summary>The packet count of the run at <paramref name="start"/> (0: none) and its stages.</summary>
    public static int Plan(ReadOnlySpan<GpuEffectPacket> effects, int start, out LookStage stages)
    {
        stages = LookStage.None;
        var rank = -1;
        var count = 0;
        for (var k = Math.Max(start, 0); k < effects.Length; k++)
        {
            var at = Array.IndexOf(Order, StageOf(effects[k]));
            if (at <= rank)
                break;
            (stages, rank, count) = (stages | Order[at], at, count + 1);
        }

        if (count >= MinRun)
            return count;
        stages = LookStage.None;
        return 0;
    }
}
