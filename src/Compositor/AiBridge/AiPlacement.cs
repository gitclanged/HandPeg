using System.Globalization;
using HandPegApp.Services;

namespace HandPegApp.Compositor.AiBridge;

/// <summary>Detected multi-GPU topology (distinct physical GPUs, excluding duplicate display listings).</summary>
public enum MultiGpuTopology
{
    None,
    SingleGpu,
    DualGpuDiscretePlusIntegrated,
    DualGpuDiscretePlusDiscrete,
    TripleGpuMixed,
}

/// <summary>High-level hardware tier derived from detected GPUs and D3D12 capability flags.</summary>
public enum HardwareTierClass
{
    Unknown,
    SoftwareFallback,
    MobileUnified,
    Mainstream,
    Enthusiast,
    Workstation,
}

/// <summary>
/// Pure-C# AI &amp; multi-GPU workload placement plan. Honors primary-GPU defaults (CLAUDE.md 8): secondary discrete GPUs and
/// integrated GPUs never receive background or AI overflow work unless explicitly opted in.
/// </summary>
public sealed record AiPlacementPlan(
    MultiGpuTopology Topology,
    HardwareTierClass Tier,
    int DistinctGpuCount,
    int PrimaryGpuIndex,
    string PrimaryGpuName,
    int? SecondaryDiscreteIndex,
    string? SecondaryDiscreteName,
    int? IntegratedGpuIndex,
    string? IntegratedGpuName,
    int? AiOverflowGpuIndex,
    string? AiOverflowGpuName,
    string ExecutionProvider,
    bool MultiGpuOverflowEnabled,
    bool IgpuOverflowEnabled,
    bool HasNvidiaCuda,
    bool HasNpu,
    string TopologyLabel,
    string Summary,
    string OverflowStatus)
{
    public bool CanMultiGpuOverflow => SecondaryDiscreteIndex is not null;

    public bool CanIgpuOverflow => IntegratedGpuIndex is not null && PrimaryGpuIndex != IntegratedGpuIndex;
}

/// <summary>
/// Automatic single/dual/triple-GPU topology detection, hardware tier classification, and opt-in Multi-GPU / iGPU overflow placement
/// for local AI models (whisper.cpp, EdgeSAM/SAM-2, RIFE, DeepFilterNet3). Runs pure in-memory over <see cref="HardwareBenchmarkResult"/>
/// with zero D3D/DXGI calls on the UI thread.
/// </summary>
public static class AiPlacement
{
    private const uint VendorNvidia = 0x10DE;
    private const long DiscreteVramFloorMb = 1024;
    private const long EnthusiastVramMb = 12288;
    private const long WorkstationVramMb = 20480;

    /// <summary>True when a benchmark adapter represents a discrete GPU (dedicated VRAM &gt;= 1 GB and non-unified).</summary>
    public static bool IsDiscrete(HardwareBenchmarkAdapter adapter) =>
        !adapter.UnifiedMemory && adapter.DedicatedVideoMemoryMb >= DiscreteVramFloorMb;

    /// <summary>True when a benchmark adapter represents an integrated / unified-memory GPU.</summary>
    public static bool IsIntegrated(HardwareBenchmarkAdapter adapter) => !IsDiscrete(adapter);

    /// <summary>Classifies the physical GPU topology from distinct (non-twin) adapters.</summary>
    public static MultiGpuTopology DetectTopology(IReadOnlyList<HardwareBenchmarkAdapter> distinctAdapters)
    {
        if (distinctAdapters.Count == 0)
            return MultiGpuTopology.None;
        if (distinctAdapters.Count == 1)
            return MultiGpuTopology.SingleGpu;
        if (distinctAdapters.Count >= 3)
            return MultiGpuTopology.TripleGpuMixed;

        var discreteCount = distinctAdapters.Count(IsDiscrete);
        return discreteCount >= 2
            ? MultiGpuTopology.DualGpuDiscretePlusDiscrete
            : MultiGpuTopology.DualGpuDiscretePlusIntegrated;
    }

    /// <summary>Human-readable badge label for a topology (&lt;= 4 words).</summary>
    public static string TopologyLabelOf(MultiGpuTopology topology) => topology switch
    {
        MultiGpuTopology.SingleGpu => "Single GPU",
        MultiGpuTopology.DualGpuDiscretePlusIntegrated => "Dual GPU (dGPU + iGPU)",
        MultiGpuTopology.DualGpuDiscretePlusDiscrete => "Dual Discrete GPU",
        MultiGpuTopology.TripleGpuMixed => "Triple GPU Setup",
        _ => "Detecting GPUs",
    };

    /// <summary>Classifies overall workstation/enthusiast/mainstream/mobile tier from primary GPU and optional D3D12 flags.</summary>
    public static HardwareTierClass ClassifyTier(HardwareBenchmarkAdapter? primary, int discreteCount, GpuCapabilityFlags dx12Flags = GpuCapabilityFlags.None)
    {
        if ((dx12Flags & GpuCapabilityFlags.Warp) != 0)
            return HardwareTierClass.SoftwareFallback;
        if (primary is null)
            return HardwareTierClass.Unknown;
        if (IsIntegrated(primary))
            return HardwareTierClass.MobileUnified;
        if (primary.DedicatedVideoMemoryMb >= WorkstationVramMb || (discreteCount >= 2 && primary.DedicatedVideoMemoryMb >= EnthusiastVramMb))
            return HardwareTierClass.Workstation;
        if (primary.DedicatedVideoMemoryMb >= EnthusiastVramMb || (dx12Flags & GpuCapabilityFlags.RayQuery) != 0)
            return HardwareTierClass.Enthusiast;
        return HardwareTierClass.Mainstream;
    }

    /// <summary>
    /// Computes the AI &amp; multi-GPU placement plan for <paramref name="profile"/> under the user's opt-in overflow toggles.
    /// Primary GPU handles all work by default; secondary discrete or iGPU overflow activates only when opted in and present.
    /// </summary>
    public static AiPlacementPlan Plan(
        HardwareBenchmarkResult? profile,
        bool enableMultiGpuOverflow,
        bool enableIgpuOverflow,
        GpuCapabilityFlags dx12Flags = GpuCapabilityFlags.None)
    {
        var distinct = profile?.Adapters.Where(a => a.SameCardAs < 0).ToList() ?? [];
        var topology = DetectTopology(distinct);
        var hasNpu = (profile?.Npus.Count ?? 0) > 0;
        var hasNvidia = distinct.Any(a => a.VendorId == VendorNvidia);

        var primary = PickPrimary(profile, distinct);
        var secondaryDiscrete = distinct
            .Where(a => primary is null || a.Index != primary.Index)
            .Where(IsDiscrete)
            .OrderByDescending(a => a.DedicatedVideoMemoryMb)
            .ThenBy(a => a.Index)
            .FirstOrDefault();
        var integrated = distinct
            .Where(a => primary is null || a.Index != primary.Index)
            .Where(IsIntegrated)
            .OrderByDescending(a => a.DedicatedVideoMemoryMb)
            .ThenBy(a => a.Index)
            .FirstOrDefault();

        var tier = ClassifyTier(primary, distinct.Count(IsDiscrete), dx12Flags);

        // Overflow routing: strict opt-in only (secondary discrete takes priority over iGPU when both are enabled).
        HardwareBenchmarkAdapter? overflow = null;
        if (enableMultiGpuOverflow && secondaryDiscrete is not null)
            overflow = secondaryDiscrete;
        else if (enableIgpuOverflow && integrated is not null)
            overflow = integrated;

        var provider = (dx12Flags & GpuCapabilityFlags.Warp) != 0 ? "CPU"
            : hasNvidia ? "CUDA / DirectML"
            : hasNpu && primary is not null && IsIntegrated(primary) ? "DirectML + NPU"
            : primary is not null ? "DirectML"
            : "CPU";

        var label = TopologyLabelOf(topology);
        var summary = topology switch
        {
            MultiGpuTopology.None => "Waiting for hardware scan",
            MultiGpuTopology.SingleGpu => string.Create(CultureInfo.InvariantCulture, $"{label} · {TierLabel(tier)} · {provider}"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{label} ({distinct.Count} GPUs) · {TierLabel(tier)}"),
        };

        var overflowStatus = overflow is not null
            ? $"AI overflow routed to {ShortGpuName(overflow.Name)}"
            : secondaryDiscrete is not null || integrated is not null
                ? "Primary GPU only (enable overflow below to offload AI)"
                : "Single GPU active (primary handles preview and AI)";

        return new AiPlacementPlan(
            Topology: topology,
            Tier: tier,
            DistinctGpuCount: distinct.Count,
            PrimaryGpuIndex: primary?.Index ?? HardwareRoles.Auto,
            PrimaryGpuName: primary?.Name ?? "Auto",
            SecondaryDiscreteIndex: secondaryDiscrete?.Index,
            SecondaryDiscreteName: secondaryDiscrete?.Name,
            IntegratedGpuIndex: integrated?.Index,
            IntegratedGpuName: integrated?.Name,
            AiOverflowGpuIndex: overflow?.Index,
            AiOverflowGpuName: overflow?.Name,
            ExecutionProvider: provider,
            MultiGpuOverflowEnabled: enableMultiGpuOverflow && secondaryDiscrete is not null,
            IgpuOverflowEnabled: enableIgpuOverflow && integrated is not null,
            HasNvidiaCuda: hasNvidia,
            HasNpu: hasNpu,
            TopologyLabel: label,
            Summary: summary,
            OverflowStatus: overflowStatus);
    }

    /// <summary>Returns the recommended optional AI pack IDs for Screen 1 based on the detected hardware.</summary>
    public static IReadOnlyList<string> RecommendOptionalPacks(HardwareBenchmarkResult? profile)
    {
        var packs = new List<string> { DependencyUpdater.PackWhisper };
        var distinct = profile?.Adapters.Where(a => a.SameCardAs < 0).ToList() ?? [];
        var primary = PickPrimary(profile, distinct);
        if (primary is not null && IsDiscrete(primary))
        {
            packs.Add(DependencyUpdater.PackEdgeSam);
            packs.Add(DependencyUpdater.PackRife);
            packs.Add(DependencyUpdater.PackDeepFilterNet3);
        }
        else if (primary is not null)
        {
            packs.Add(DependencyUpdater.PackDeepFilterNet3);
        }

        if (distinct.Any(a => a.VendorId == VendorNvidia))
            packs.Add(DependencyUpdater.PackNvidiaCuda);
        return packs;
    }

    /// <summary>Display label for a hardware tier (&lt;= 2 words).</summary>
    public static string TierLabel(HardwareTierClass tier) => tier switch
    {
        HardwareTierClass.Workstation => "Workstation",
        HardwareTierClass.Enthusiast => "Enthusiast",
        HardwareTierClass.Mainstream => "Mainstream",
        HardwareTierClass.MobileUnified => "Unified",
        HardwareTierClass.SoftwareFallback => "Software",
        _ => "Auto",
    };

    private static HardwareBenchmarkAdapter? PickPrimary(HardwareBenchmarkResult? profile, List<HardwareBenchmarkAdapter> distinct)
    {
        if (distinct.Count == 0)
            return null;
        if (profile?.Recommended.Compositor is >= 0 and var rec && distinct.FirstOrDefault(a => a.Index == rec) is { } recommended)
            return recommended;
        return distinct
            .OrderByDescending(IsDiscrete)
            .ThenByDescending(a => a.DedicatedVideoMemoryMb)
            .ThenBy(a => a.Index)
            .First();
    }

    private static string ShortGpuName(string name)
    {
        var cleaned = name.Replace("(R)", "", StringComparison.Ordinal).Replace("(TM)", "", StringComparison.Ordinal).Trim();
        return cleaned.Length <= 28 ? cleaned : cleaned[..28].TrimEnd();
    }
}
