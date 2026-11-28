namespace HandPegApp.Services;

// ----- Multi-GPU (Pass 6.0B2) -----
// Settings > Export & Hardware > Multi-GPU: a master toggle plus per-workload overrides (user decision), the opt-in integrated /
// unified-memory overflow, the secondary card, the advanced Decode Lanes Override, and a live readout of who owns each workload
// (Compositor.MultiGpuDiagnostics). Every default is Off: one GPU, one fault domain (Section 8). Compositor.MultiGpuPolicy resolves them.

public sealed partial class AppSettings
{
    /// <summary>Per-workload override values: "auto" follows the master toggle, "on" opts the workload in, "off" keeps it on the Compositor GPU.</summary>
    public const string MultiGpuFollow = "auto", MultiGpuOn = "on", MultiGpuOff = "off";

    /// <summary>The override choices, in list order.</summary>
    public static IReadOnlyList<string> MultiGpuOverrides { get; } = [MultiGpuFollow, MultiGpuOn, MultiGpuOff];

    /// <summary>
    /// Multi-GPU master toggle: off (default) keeps every workload on the Compositor GPU. On lets Track 2+ decode, strips and scrubber,
    /// AI and the Encoded Preview use the ranked second GPU (MultiGpuPolicy.Resolve). Applied at the next worker start.
    /// </summary>
    public bool MultiGpuEnabled { get; set; }

    /// <summary>Video Track 2+ decode in an isolated worker on the second GPU, frames handed across (auto / on / off).</summary>
    public string MultiGpuTrackDecode { get; set; } = MultiGpuFollow;

    /// <summary>GpuProgramStrip, the Sequence Overview Scrubber and hover previews on the second GPU (auto / on / off).</summary>
    public string MultiGpuStrips { get; set; } = MultiGpuFollow;

    /// <summary>HandPeg.AiWorker.exe jobs routed by VRAM fit, activity and speed across the GPUs (auto / on / off; AiRouting).</summary>
    public string MultiGpuAi { get; set; } = MultiGpuFollow;

    /// <summary>The Live Encoded Preview and export fed across to the export encoder's card, e.g. QSV on an Arc (auto / on / off).</summary>
    public string MultiGpuEncodedPreview { get; set; } = MultiGpuFollow;

    /// <summary>
    /// Opt-in Tier 3: an integrated / unified-memory GPU may take offloaded work (AI included; user decision) when at least 16 GB of
    /// system memory is free (GpuPool.IntegratedEligible). Off by default: discrete secondary GPUs only.
    /// </summary>
    public bool MultiGpuIntegratedOverflow { get; set; }

    /// <summary>The second GPU: -1 Auto (the Tier 2 card with the most VRAM, never DXGI index 0 by assumption), else a DXGI index.</summary>
    public int MultiGpuSecondaryAdapter { get; set; } = HardwareRoles.Auto;

    /// <summary>
    /// Advanced Decode Lanes Override: 0 Auto (VideoDecodePolicy's table), else 1, 2 or 3 VideoDecode queues. A fault's sticky step-down
    /// and AMD VCN's single serialized queue always win (MultiGpuPolicy.DecodeQueues). Applied at the next worker start.
    /// </summary>
    public int MultiGpuDecodeLanes { get; set; }
}
