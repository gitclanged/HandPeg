using System.Collections.Concurrent;
using System.Globalization;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

/// <summary>
/// Pure-C# vendor/device hardware decode-lane policy (zero JSON): maximum concurrent D3D12 VideoDecode queues, per-queue in-flight cap
/// (0 = unbounded), whether background FFmpeg workers may use D3D11VA on this card, and whether D3D12 Video Encode (EstimateMotion) must
/// serialize with Video Decode on the shared media engine.
/// </summary>
internal readonly record struct DecodeLanePolicy(
    int Queues,
    int MaxInFlight,
    bool AllowBackgroundD3D11Va,
    bool SerializeVideoEncode,
    string Family);

internal static partial class VideoDecodePolicy
{
    public const uint NvidiaVendor = 0x10DE;
    public const uint IntelVendor = 0x8086;
    public const uint QualcommVendor = 0x5143;
    public const uint QualcommAcpiVendor = 0x4D4F4351; // 'QCOM' (Windows on ARM DXGI)

    /// <summary>Maximum native D3D12 VideoDecode queues a single compositor device will allocate.</summary>
    public const int MaxDecodeQueues = 3;

    // Sticky per-adapter-LUID step-down latched on any VideoDecode / VideoEncode fence timeout or DeviceRemoved: forces 1 decode queue,
    // MaxInFlight = 1, and serialized VideoEncode for the remainder of the process lifetime.
    private static readonly ConcurrentDictionary<long, string> SteppedDown = new();

    /// <summary>
    /// Static PCI (VendorId, DeviceId) decode-lane table with conservative vendor-safe defaults for unlisted GPUs.
    /// <list type="bullet">
    /// <item>AMD (0x1002): 1 serialized pipelined queue (MaxInFlight = 2) on every card including dual-VCN Navi 31/32/48 — D3D12 exposes no
    /// physical VCN affinity API and AMD WDDM VidSch exhibits BugCheck 0x119 (Param1 = 1) under concurrent VCN contexts.</item>
    /// <item>NVIDIA (0x10DE): 1 queue for 1x NVDEC consumer cards (Ada/Ampere/Turing/RTX 5070/5070 Ti), 2 queues for 2x NVDEC Blackwell
    /// (RTX 5090/5080), 3 queues for 3x+ NVDEC workstation/datacenter cards (RTX 6000 Ada, L40/L40S, L4, A100, H100); unlisted default = 1.</item>
    /// <item>Intel (0x8086): 2 queues for verified 2x VDBox/MFX Arc Alchemist/Battlemage/Meteor/Arrow/Lunar Lake SKUs; 1 queue for 1x VDBox
    /// (A380/A310) and unlisted default.</item>
    /// <item>Qualcomm Adreno (0x5143 / 0x4D4F4351): 1 queue (single hardware decode core on Snapdragon X).</item>
    /// <item>Unknown / unlisted vendors: conservative 1 queue, MaxInFlight = 2, no background D3D11VA, serialized VideoEncode.</item>
    /// </list>
    /// </summary>
    public static DecodeLanePolicy ForAdapter(uint vendorId, uint deviceId) => vendorId switch
    {
        AmdVendor => AmdPolicy(deviceId),
        NvidiaVendor => NvidiaPolicy(deviceId),
        IntelVendor => IntelPolicy(deviceId),
        QualcommVendor or QualcommAcpiVendor => new(1, 0, AllowBackgroundD3D11Va: true, SerializeVideoEncode: false, "Qualcomm Adreno"),
        _ => new(1, AmdDecodesInFlight, AllowBackgroundD3D11Va: false, SerializeVideoEncode: true, "Unlisted GPU (conservative)"),
    };

    private static DecodeLanePolicy AmdPolicy(uint deviceId)
    {
        var family = deviceId switch
        {
            0x7550 => "AMD RDNA 4 Navi 48 (2x VCN 5.0, serialized 1q)",
            0x7590 => "AMD RDNA 4 Navi 44 (1x VCN 5.0)",
            0x744C => "AMD RDNA 3 Navi 31 (2x VCN 4.0, serialized 1q)",
            0x747E => "AMD RDNA 3 Navi 32 (2x VCN 4.0, serialized 1q)",
            0x7480 => "AMD RDNA 3 Navi 33 (1x VCN 4.0)",
            0x73BF or 0x73AF => "AMD RDNA 2 Navi 21 (2x VCN 3.0, serialized 1q)",
            0x73DF => "AMD RDNA 2 Navi 22 (1x VCN 3.0)",
            0x73FF => "AMD RDNA 2 Navi 23 (1x VCN 3.0)",
            0x15BF => "AMD RDNA 3 Phoenix/Hawk Point iGPU (1x VCN 4.0)",
            0x150E or 0x1586 => "AMD RDNA 3.5 Strix iGPU (1x VCN 4.0.5)",
            _ => "AMD VCN (default, serialized 1q)",
        };
        return new(1, AmdDecodesInFlight, AllowBackgroundD3D11Va: false, SerializeVideoEncode: true, family);
    }

    private static DecodeLanePolicy NvidiaPolicy(uint deviceId) => deviceId switch
    {
        // 3x+ NVDEC workstation / datacenter cards (capped at MaxDecodeQueues = 3).
        0x26B1 => new(3, 0, true, false, "NVIDIA RTX 6000 Ada (3x NVDEC)"),
        0x26B9 or 0x26B5 => new(3, 0, true, false, "NVIDIA L40S / L40 (3x NVDEC)"),
        0x27B8 => new(3, 0, true, false, "NVIDIA L4 (4x NVDEC, 3q cap)"),
        0x20B5 or 0x20B0 or 0x20B2 => new(3, 0, true, false, "NVIDIA A100 (5x NVDEC, 3q cap)"),
        0x2331 or 0x2330 => new(3, 0, true, false, "NVIDIA H100 (7x NVDEC, 3q cap)"),

        // 2x NVDEC Blackwell desktop cards.
        0x2B85 => new(2, 0, true, false, "NVIDIA RTX 5090 (2x NVDEC)"),
        0x2C02 => new(2, 0, true, false, "NVIDIA RTX 5080 (2x NVDEC)"),

        // 1x NVDEC consumer cards (Blackwell GB203/GB205 cutdowns, Ada Lovelace, Ampere).
        0x2C05 => new(1, 0, true, false, "NVIDIA RTX 5070 Ti (1x NVDEC)"),
        0x2F04 => new(1, 0, true, false, "NVIDIA RTX 5070 (1x NVDEC)"),
        0x2684 => new(1, 0, true, false, "NVIDIA RTX 4090 (1x NVDEC)"),
        0x2702 or 0x2704 => new(1, 0, true, false, "NVIDIA RTX 4080 / 4080 SUPER (1x NVDEC)"),
        0x2705 => new(1, 0, true, false, "NVIDIA RTX 4070 Ti SUPER (1x NVDEC)"),
        0x2782 or 0x2783 or 0x2786 => new(1, 0, true, false, "NVIDIA RTX 4070 / SUPER / Ti (1x NVDEC)"),
        0x2803 or 0x2788 => new(1, 0, true, false, "NVIDIA RTX 4060 Ti (1x NVDEC)"),
        0x2204 or 0x2206 or 0x2216 or 0x2484 or 0x2503 or 0x2487 => new(1, 0, true, false, "NVIDIA RTX 30 series (1x NVDEC)"),

        // Conservative vendor-safe default: unlisted NVIDIA GPUs use 1 queue so single-NVDEC cards do not create idle extra queues.
        _ => new(1, 0, true, false, "NVIDIA NVDEC (default 1q)"),
    };

    private static DecodeLanePolicy IntelPolicy(uint deviceId) => deviceId switch
    {
        // 2x VDBox / MFX discrete Arc (Battlemage BMG-G21, Alchemist ACM-G10) and Core Ultra iGPUs (Meteor / Arrow / Lunar Lake).
        0xE20B or 0xE20C => new(2, 0, true, false, "Intel Arc Battlemage B580 / B570 (2x VDBox)"),
        0x56A0 or 0x56A1 or 0x56A2 => new(2, 0, true, false, "Intel Arc Alchemist A770 / A750 / A580 (2x VDBox)"),
        0x7D55 => new(2, 0, true, false, "Intel Arc Meteor Lake iGPU (2x VDBox)"),
        0x7D51 => new(2, 0, true, false, "Intel Arc Arrow Lake iGPU (2x VDBox)"),
        0x64A0 => new(2, 0, true, false, "Intel Arc Lunar Lake iGPU (2x VDBox)"),

        // 1x VDBox / MFX discrete Arc (Alchemist ACM-G11).
        0x56A5 or 0x56A6 => new(1, 0, true, false, "Intel Arc Alchemist A380 / A310 (1x VDBox)"),

        // Conservative vendor-safe default for unlisted Intel GPUs.
        _ => new(1, 0, true, false, "Intel MFX / VDBox (default 1q)"),
    };

    /// <summary>True once <paramref name="adapterLuid"/> latched a sticky runtime step-down after a fence timeout or DeviceRemoved.</summary>
    public static bool IsSteppedDown(long adapterLuid) => SteppedDown.ContainsKey(adapterLuid);

    /// <summary>
    /// Sticky runtime step-down: after a fence timeout or DeviceRemoved on <paramref name="adapterLuid"/>, collapses future decode lanes to
    /// 1 queue, caps in-flight decodes at 1, and serializes VideoEncode against VideoDecode. Returns true on the first latch.
    /// </summary>
    public static bool StepDown(long adapterLuid, string reason)
    {
        if (!SteppedDown.TryAdd(adapterLuid, reason))
            return false;
        GpuNativeBreadcrumbs.Mark("VcnPolicy", string.Create(CultureInfo.InvariantCulture,
            $"sticky step-down to 1 decode queue (MaxInFlight=1) on adapter LUID 0x{adapterLuid:X}: {reason}"));
        return true;
    }

    /// <summary>Effective VideoDecode queue count for the adapter (1 after sticky step-down).</summary>
    public static int EffectiveDecodeQueues(uint vendorId, uint deviceId, long adapterLuid) =>
        IsSteppedDown(adapterLuid) ? 1 : Math.Clamp(ForAdapter(vendorId, deviceId).Queues, 1, MaxDecodeQueues);

    /// <summary>Effective in-flight decode cap for the adapter (1 after sticky step-down; 0 = unbounded).</summary>
    public static int EffectiveDecodesInFlight(uint vendorId, uint deviceId, long adapterLuid) =>
        IsSteppedDown(adapterLuid) ? 1 : ForAdapter(vendorId, deviceId).MaxInFlight;

    /// <summary>True when VideoEncode (HardwareMotion) must serialize against VideoDecode on the shared VCN/media engine.</summary>
    public static bool EffectiveSerializeVideoEncode(uint vendorId, uint deviceId, long adapterLuid) =>
        IsSteppedDown(adapterLuid) || ForAdapter(vendorId, deviceId).SerializeVideoEncode;

    /// <summary>Test seam: clears the sticky step-down latch between golden cases.</summary>
    internal static void ResetStepDownForTests() => SteppedDown.Clear();
}
