using System.Globalization;
using HandPegApp.Compositor;

namespace HandPegApp.Services;

/// <summary>
/// Pass 6.0B2: the editor's side of the opt-in Multi-GPU offloads for one compositor worker's control block. <see cref="Apply"/> writes what
/// the settings resolved (MultiGpuControl.MultiGpuEnable, the Decode Lanes Override) so the worker takes part only in offloads the user opted
/// into; <see cref="CrossAdapterArguments"/> builds the isolated Track 2+ decode worker's command line on the owning secondary GPU. Every
/// default resolves to nothing: no bit set, no secondary worker, one fault domain (Section 8).
/// </summary>
internal static class CompositorMultiGpu
{
    /// <summary>
    /// The enable bits the current settings resolve for the player's worker (none unless a workload is offloaded and unfaulted).
    /// <paramref name="activeEncoder"/>: the active export's resolved video encoder (the project's or Export tab's, e.g. "hevc_qsv"), so the
    /// Encoded Preview offload follows the encoder actually selected (Section 8); null falls back to the default video encoder.
    /// </summary>
    public static MultiGpuEnableBits Resolve(string? activeEncoder = null)
    {
        // Every default (master off, each override following it) resolves to nothing without listing the adapters.
        var choice = MultiGpuChoice.From(AppSettings.Current);
        if (!MultiGpuPolicy.WorkloadOn(GpuWorkload.TrackDecode, choice) && !MultiGpuPolicy.WorkloadOn(GpuWorkload.EncodedPreview, choice))
            return MultiGpuEnableBits.None;
        var bits = MultiGpuEnableBits.None;
        if (DecodeLanes().Count > 0) // Pass 6.0.3: any striped decode lane (a Tier 2 card, or the eligible Tier 3 iGPU)
            bits |= MultiGpuEnableBits.CrossAdapterDecode;
        if (GpuAdapters.OwnerOf(GpuWorkload.EncodedPreview, EncoderVendor(activeEncoder)) is { Offloaded: true } encode && !MultiGpuFaults.IsFaulted(encode.Luid))
            bits |= MultiGpuEnableBits.CrossAdapterEncode;
        return bits;
    }

    /// <summary>
    /// Writes the Decode Lanes Override (0 Auto, 1-3) into a worker's control block, and for the player's worker (<paramref name="offloads"/>)
    /// the resolved offloads (others: none): read by the worker as it starts (F17: Dx12Device.NextVideoDecode's queues) and every turn
    /// (CompositorWorker.CrossAdapterTurn, the Live Encoded Preview's encoder card). CompositorClient calls it before the worker starts.
    /// </summary>
    public static void Apply(ref ControlBlock control, bool offloads, string? activeEncoder = null)
    {
        Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.MultiGpuEnable), offloads ? (int)Resolve(activeEncoder) : 0);
        var lanes = AppSettings.Current.MultiGpuDecodeLanes;
        Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.DecodeLanesOverride), lanes is >= 1 and <= VideoDecodePolicy.MaxDecodeQueues ? lanes : 0);
    }

    /// <summary>
    /// The isolated Track 2+ decode worker's arguments (after the program path): its own control plane <paramref name="ownBaseName"/> on the
    /// owning secondary adapter, handing frames to <paramref name="primaryBaseName"/>'s lane <paramref name="lane"/>; null when Track 2+ decode
    /// is not offloaded (or its card faulted this session).
    /// </summary>
    public static IReadOnlyList<string>? CrossAdapterArguments(string ownBaseName, string primaryBaseName, int lane) =>
        DecodeLanes().FirstOrDefault(l => l.Lane == lane) is { Member.Adapter.Luid: not 0 } owned
            ? CrossAdapterArguments(ownBaseName, primaryBaseName, lane, owned.Member.Adapter.Index)
            : null;

    /// <summary>Pass 6.0.3: lane <paramref name="lane"/>'s worker arguments on the DXGI adapter <paramref name="adapterIndex"/> (DecodeLanes' member).</summary>
    public static IReadOnlyList<string> CrossAdapterArguments(string ownBaseName, string primaryBaseName, int lane, int adapterIndex) =>
        [CompositorWorker.Argument, ownBaseName, adapterIndex.ToString(CultureInfo.InvariantCulture), CompositorWorker.CrossAdapterOption, primaryBaseName,
            Math.Clamp(lane, 0, CrossAdapterContract.MaxLanes - 1).ToString(CultureInfo.InvariantCulture)];

    /// <summary>
    /// Pass 6.0.3: the striped decode lanes the settings resolve now (DecodeStriping.Lanes over GpuAdapters.Pool: every unfaulted Tier 2 card
    /// and the Tier 3 iGPU when opted in with 16 GB free, at most CrossAdapterContract.MaxLanes); empty by default (Section 8).
    /// </summary>
    public static IReadOnlyList<DecodeStripeLane> DecodeLanes()
    {
        var choice = MultiGpuChoice.From(AppSettings.Current);
        return MultiGpuPolicy.WorkloadOn(GpuWorkload.TrackDecode, choice) ? DecodeStriping.Lanes(choice, GpuAdapters.Pool, GpuAdapters.FreeSystemMemory) : [];
    }

    // The export encoder's vendor (QSV Intel, AMF AMD, NVENC NVIDIA), else 0 (Media Foundation / software: the Compositor GPU's own): the
    // active export's encoder when known (F13), else the default video encoder.
    private static uint EncoderVendor(string? activeEncoder)
    {
        var encoder = (string.IsNullOrWhiteSpace(activeEncoder) ? AppSettings.Current.DefaultVideoEncoder : activeEncoder) ?? "";
        return encoder.EndsWith("_qsv", StringComparison.OrdinalIgnoreCase) ? 0x8086u
            : encoder.EndsWith("_amf", StringComparison.OrdinalIgnoreCase) ? 0x1002u
            : encoder.EndsWith("_nvenc", StringComparison.OrdinalIgnoreCase) ? 0x10DEu
            : 0u;
    }
}
