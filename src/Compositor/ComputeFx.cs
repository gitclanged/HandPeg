using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Models.Effects;

namespace HandPegApp.Compositor;

// ----- Pass 6.0.1 (W0 contract): compute FX beyond CSLook -----
//
// ColorChain: a run of point colour packets (Color Studio, Hue / Saturation, Color Temperature, Color Balance) runs in the user's order as
// ONE Shader Model 6.6 compute dispatch (CSColorChain, Shaders\Dx12\ColorChain.hlsl, Wave 1) instead of one PS* render pass per packet:
// read and unpremultiplied once, each op applying its ported pass's formula (Effects.hlsl PSColorStudio / PSHueSaturation /
// PSColorTemperature / PSColorBalance, each ending in saturate as they do; FP16 where the device has native 16-bit ops), premultiplied and
// written once to an RGBA16F UAV. The plan never reorders a stack and a lone op keeps its ported pass. SceneRenderer.TryFusedColor runs it
// under FusedKernel.Look (HANDPEG_FUSED_KERNELS=0 draws every ported pass: gpu-scene-differential parity) and declines while the shader
// library lacks the entry, so the ported passes stay the fallback.
// ComputeFxDefaults: compute SPD Halation Glow by default only while its differential parity holds (user decision: a parity miss ships
// default-off). AsyncComputePolicy / AsyncComputeStats: compute FX overlap onto the async compute queue on big discrete cards only, and the
// per-play telemetry line. SceneRenderer.HardwareMotionLive: hardware EstimateMotion yields to shader FlowOf while playing on AMD VCN.

/// <summary>CSColorChain's op codes (ColorChain.hlsl CHAIN_*), one per fusable slot.</summary>
internal enum ColorOp : uint
{
    None = 0,

    /// <summary>PSColorStudio: P = Packet, Q = Packet1 (always a pair); the layer's curve (Aux) and LUT (MoreX, size in Tables.X).</summary>
    Studio = 1,

    /// <summary>PSHueSaturation: P0 hue degrees, P1 saturation.</summary>
    HueSaturation = 2,

    /// <summary>PSColorTemperature: P0 kelvin, P1 mix, P2 preserve lightness.</summary>
    Temperature = 3,

    /// <summary>PSColorBalance: P0..P7 rs gs bs rm gm bm rh gh, Q0 bh, Q1 preserve lightness (the paired packet, default when absent).</summary>
    Balance = 4,
}

/// <summary>One op (ColorChain.hlsl ChainOp, 80 bytes): its code, Color Studio's table use and LUT mix, then P0..P7 and Q0..Q7.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ColorChainOp
{
    public uint Op, Lut, Curve;
    public float Mix;
    public Vector4 P0123, P4567, Q0123, Q4567;
}

[InlineArray(ColorChain.MaxOps)]
internal struct ColorChainOps
{
    private ColorChainOp _first;
}

/// <summary>ColorChainConstants (ColorChain.hlsl, b0): op count, flags, the shared tables, then <see cref="ColorChain.MaxOps"/> ops: 672 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ColorChainConstants
{
    public uint Count, Flags, Reserved0, Reserved1;

    /// <summary>X: the layer's LUT size (0: none), Y Z W reserved.</summary>
    public Vector4 Tables;

    public ColorChainOps Ops;
}

/// <summary>Which consecutive point colour packets one CSColorChain dispatch replaces (pure; goldens).</summary>
internal static class ColorChain
{
    public const string Entry = "CSColorChain";

    /// <summary>Ops per dispatch, and the fewest worth fusing (a lone op is one dispatch either way).</summary>
    public const int MaxOps = 8, MinRun = 2;

    /// <summary>The source is premultiplied (a working texture): ColorChainConstants.Flags bit 0.</summary>
    public const uint FlagPremultiplied = 0x1;

    /// <summary>
    /// Color Studio runs in the chain (CHAIN_STUDIO, PSColorStudio ported into ColorChain.hlsl with the layer's curve and LUT). False would
    /// end a run at a Studio packet and keep its ported pass (RunColorStudio), so the plan never hands the kernel an op it does not draw.
    /// </summary>
    public const bool StudioFused = true;

    /// <summary>The op a slot maps to (None: not a chain op).</summary>
    public static ColorOp OpOf(GpuShaderSlot slot) => slot switch
    {
        GpuShaderSlot.ColorStudio => ColorOp.Studio,
        GpuShaderSlot.HueSaturation => ColorOp.HueSaturation,
        GpuShaderSlot.ColorTemperature => ColorOp.Temperature,
        GpuShaderSlot.ColorBalance => ColorOp.Balance,
        _ => ColorOp.None,
    };

    /// <summary>
    /// Packets of the run at <paramref name="start"/> (0: none) and its op count in <paramref name="ops"/>. Studio and Balance take the next
    /// packet of their own slot as their pair (SceneRenderer.Paired); at most <see cref="MaxOps"/> ops, at least <see cref="MinRun"/>.
    /// </summary>
    public static int Plan(ReadOnlySpan<GpuEffectPacket> effects, int start, out int ops)
    {
        ops = 0;
        var from = Math.Max(start, 0);
        var k = from;
        while (k < effects.Length && ops < MaxOps)
        {
            var op = OpOf(effects[k].Slot);
            if (op == ColorOp.None || (op == ColorOp.Studio && !StudioFused))
                break;
            var paired = op is ColorOp.Studio or ColorOp.Balance && k + 1 < effects.Length && effects[k + 1].Slot == effects[k].Slot;
            (k, ops) = (k + (paired ? 2 : 1), ops + 1);
        }

        if (ops >= MinRun)
            return k - from;
        ops = 0;
        return 0;
    }

    /// <summary>One op's constants from its packet and pair (Studio's table use filled by the caller).</summary>
    public static ColorChainOp Of(ColorOp op, in GpuEffectPacket p, in GpuEffectPacket q) => new()
    {
        Op = (uint)op,
        P0123 = new(p.P0, p.P1, p.P2, p.P3),
        P4567 = new(p.P4, p.P5, p.P6, p.P7),
        Q0123 = new(q.P0, q.P1, q.P2, q.P3),
        Q4567 = new(q.P4, q.P5, q.P6, q.P7),
    };
}

/// <summary>Pass 6.0.1 defaults on top of FusedKernels.Resolve (FusedKernels.cs keeps SPD glow opt-in by name).</summary>
internal static class ComputeFxDefaults
{
    /// <summary>
    /// Compute SPD Halation Glow by default. False: the ported Kawase glow's references (compositor-parity Fx, gpu-scene-differential)
    /// are not yet met by the SPD filter (FusedKernels.Resolve: "no pixel parity"); user decision (Pass 6.0.1): a parity miss ships
    /// default-off. Turned on only with the spd-glow parity golden passing within <see cref="SpdGlowParityDb"/>.
    /// </summary>
    public const bool SpdGlowOn = false;

    /// <summary>The luma PSNR (dB, 2 x 2 blocks) SPD glow must hold against the ported glow to be a default.</summary>
    public const double SpdGlowParityDb = 38;

    /// <summary>
    /// <paramref name="resolved"/> (FusedKernels.Resolve) plus SPD glow when <paramref name="spdGlowOn"/>, the device runs the kernels and
    /// <paramref name="asked"/> (HANDPEG_FUSED_KERNELS) does not leave glow out ("0", or a list without it). Pure; goldens.
    /// </summary>
    public static FusedKernel Apply(FusedKernel resolved, bool runsKernels, string? asked, bool spdGlowOn = SpdGlowOn) =>
        spdGlowOn && runsKernels && (FusedKernels.Parse(asked) & FusedKernel.SpdGlow) != 0 ? resolved | FusedKernel.SpdGlow : resolved;

    /// <summary>The renderer's set on <paramref name="gpu"/>: Resolve, then <see cref="Apply"/>.</summary>
    public static FusedKernel For(Dx12Device? gpu, FusedKernel resolved, string? asked) =>
        Apply(resolved, gpu is not null && Dx12Passes.Supported(gpu), asked);
}

/// <summary>Why a compute-FX dispatch ran on the graphics queue instead of the async compute queue (AsyncComputeStats).</summary>
internal enum AsyncComputeDecline
{
    /// <summary>Not a big discrete card, WARP, unified memory, or HANDPEG_ASYNC_COMPUTE=0 (AsyncComputePolicy.Allowed).</summary>
    Policy,

    /// <summary>The device has no compute queue (Dx12Device, Wave 1) or it failed.</summary>
    NoQueue,

    /// <summary>The next pass reads the result at once: nothing to overlap with.</summary>
    Dependent,
}

/// <summary>Where compute FX may overlap onto the async compute queue (pure; goldens).</summary>
internal static class AsyncComputePolicy
{
    /// <summary>"0" / "off" keeps every dispatch on the graphics queue; "force" overlaps on any device (goldens, harness runs on WARP).</summary>
    public const string Variable = "HANDPEG_ASYNC_COMPUTE";

    /// <summary>
    /// Big discrete cards only (MemoryTier.IsBigCard: not WARP, not unified memory, over 4 GB of their own), unless turned off or forced.
    /// </summary>
    public static bool Allowed(bool software, bool unifiedMemory, long dedicatedBytes, string? asked)
    {
        var text = asked?.Trim() ?? "";
        if (text == "0" || text.Equals("off", StringComparison.OrdinalIgnoreCase) || text.Equals("none", StringComparison.OrdinalIgnoreCase))
            return false;
        return text.Equals("force", StringComparison.OrdinalIgnoreCase) || MemoryTier.IsBigCard(software, unifiedMemory, dedicatedBytes);
    }

    /// <summary>
    /// The reason a dispatch the graphics list consumes at once stays there: Policy (not <paramref name="allowed"/>), NoQueue (the compute
    /// queue was not made), else Dependent. Pure; goldens.
    /// </summary>
    public static AsyncComputeDecline DeclineOf(bool allowed, bool queueMade) =>
        !allowed ? AsyncComputeDecline.Policy : !queueMade ? AsyncComputeDecline.NoQueue : AsyncComputeDecline.Dependent;
}

/// <summary>
/// Async Compute overlap telemetry: compute-FX dispatches of one play, those overlapped onto the async compute queue and why the rest were
/// not; SceneRenderer logs one line when a play ends (<see cref="Line"/>). Render thread only.
/// </summary>
internal sealed class AsyncComputeStats
{
    private readonly int[] _declined = new int[3];

    public int Dispatches { get; private set; }

    public int Overlapped { get; private set; }

    public int Declined(AsyncComputeDecline reason) => _declined[(int)reason];

    /// <summary>
    /// <paramref name="dispatches"/> issued dispatches (review F13: each counted as it is issued, on the queue that runs it): overlapped, or
    /// on the graphics queue for <paramref name="reason"/>.
    /// </summary>
    public void Record(bool overlapped, AsyncComputeDecline reason = AsyncComputeDecline.Policy, int dispatches = 1)
    {
        if (dispatches <= 0)
            return;
        Dispatches += dispatches;
        if (overlapped)
            Overlapped += dispatches;
        else
            _declined[(int)reason] += dispatches;
    }

    public void Reset()
    {
        (Dispatches, Overlapped) = (0, 0);
        Array.Clear(_declined);
    }

    /// <summary>The play's line (null with no dispatch).</summary>
    public string? Line(int frames) => Dispatches == 0 ? null : FormattableString.Invariant(
        $"Async Compute: a play of {frames} frames, {Dispatches} compute-FX dispatches, {Overlapped} overlapped; on the graphics queue: {Declined(AsyncComputeDecline.Policy)} by policy, {Declined(AsyncComputeDecline.NoQueue)} no queue, {Declined(AsyncComputeDecline.Dependent)} dependent");
}
