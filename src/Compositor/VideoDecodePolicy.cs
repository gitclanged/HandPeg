namespace HandPegApp.Compositor;

/// <summary>
/// Who may hold a decode engine context on the card, and how native decodes reach it (Pass 6.0A5 fix for BugCheck 0x119
/// VIDEO_SCHEDULER_INTERNAL_ERROR, Param1 1 "invalid fence ID", on an RX 7900 XTX: a background strip worker and the viewport worker each
/// hung in a VideoDecode fence wait 190 ms apart, then the TDR reset bugchecked).
/// <list type="bullet">
/// <item>Only the main viewport worker owns an ID3D12VideoDecoder and its reference-only DPB: background workers (Overview Scrubber,
/// filmstrips; <see cref="BackgroundWorkerBit"/>) never open the native D3D12 Video path, and on AMD never FFmpeg's D3D11VA on the card
/// either; they decode on the CPU (Media Foundation, else FFmpeg).</item>
/// <item>On AMD every native decoder of a device records for one VideoDecode queue (never VideoDecode2: the decode engine runs one
/// picture at a time anyway) and at most <see cref="AmdDecodesInFlight"/> submissions are in flight on it (Dx12Queue.SubmitDecode).</item>
/// </list>
/// </summary>
internal static partial class VideoDecodePolicy
{
    public const uint AmdVendor = 0x1002;

    /// <summary>ControlBlock.SoftwareDecodeRequest bits: CPU decode (Settings), and a background (strip) worker.</summary>
    public const int SoftwareDecodeBit = 1, BackgroundWorkerBit = 2;

    /// <summary>VideoDecode submissions in flight at once on AMD (the rest wait on the CPU before ExecuteCommandLists).</summary>
    public const int AmdDecodesInFlight = 2;

    /// <summary>True when the request asks for hardware decode (bit 0 clear).</summary>
    public static bool HardwareRequested(int request) => (request & SoftwareDecodeBit) == 0;

    /// <summary>True when the request comes from a background (strip) worker.</summary>
    public static bool IsBackground(int request) => (request & BackgroundWorkerBit) != 0;

    /// <summary>The worker may own a native ID3D12VideoDecoder: the main viewport worker only, on every vendor.</summary>
    public static bool NativeAllowed(bool backgroundWorker) => !backgroundWorker;

    /// <summary>The worker may decode on the card through FFmpeg (D3D11VA): not a background worker on AMD.</summary>
    public static bool CardDecodeAllowed(uint vendor, bool backgroundWorker) => !backgroundWorker || vendor != AmdVendor;

    /// <summary>Native decoders of this vendor's device share one VideoDecode queue.</summary>
    public static bool SingleDecodeQueue(uint vendor) => vendor == AmdVendor;

    /// <summary>The VideoDecode queue's in-flight cap for this vendor's device; 0 is unbounded.</summary>
    public static int DecodesInFlight(uint vendor) => SingleDecodeQueue(vendor) ? AmdDecodesInFlight : 0;
}
