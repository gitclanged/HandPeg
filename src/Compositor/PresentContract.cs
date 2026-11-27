using HandPegApp.Models.Timeline;

namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 C (W0 contract): worker-owned presentation, VRR, HDR output transforms, hardware motion estimation -----
//
// The editor makes a DirectComposition surface handle, duplicates it into the worker and publishes it (NextGenControl.PresentSurface*);
// the worker makes its own flip-model swap chain for it (IDXGIFactoryMedia::CreateSwapChainForCompositionSurfaceHandle) and presents each
// player frame there: no editor D3D12 device, per-frame copy or cross-process fence wait, and MPO / independent flip become possible.
// Without the capability, or after a failure (PresentFailures), the editor-side present path stays (user decision: kept as fallback).

/// <summary>How player frames reach the screen (NextGenControl.PresentActiveMode).</summary>
internal enum PresentMode
{
    /// <summary>The editor copies the output slot into its own swap chain (pre-6.0A5; the fallback).</summary>
    EditorCopy = 0,

    /// <summary>The worker presents on its composition swap chain, vsynced.</summary>
    Composition = 1,

    /// <summary>The worker presents with tearing at content rate (fullscreen VRR).</summary>
    CompositionTearing = 2,
}

/// <summary>What the editor asks of the worker's presentation (NextGenControl.PresentRequestFlags).</summary>
[Flags]
internal enum PresentRequest
{
    None = 0,

    /// <summary>A surface handle is published: present on the worker's swap chain.</summary>
    Composition = 0x1,

    /// <summary>The viewport fills a monitor (fullscreen player).</summary>
    Fullscreen = 0x2,

    /// <summary>Variable refresh allowed (the setting; on by default in fullscreen, user decision).</summary>
    AllowTearing = 0x4,

    /// <summary>HDR output allowed where the monitor is in advanced color mode.</summary>
    Hdr = 0x8,
}

/// <summary>The output transform PSFinal applies to the linear-light canvas.</summary>
internal enum OutputTransform
{
    /// <summary>Gamma-encoded SDR (BGRA8 sRGB swap chains, NV12 exports): PSFinal as before 6.0A5.</summary>
    SdrGamma = 0,

    /// <summary>Linear BT.709 scaled so SDR white is SdrWhiteNits (FP16 scRGB swap chains: 1.0 = 80 nits).</summary>
    ScRgbLinear = 1,

    /// <summary>BT.2020 SMPTE ST 2084 (HDR10 swap chains, PQ P010 exports).</summary>
    Pq = 2,

    /// <summary>BT.2020 ARIB STD-B67 (HLG P010 exports).</summary>
    Hlg = 3,
}

/// <summary>A frame's output: its transform, the level SDR white maps to and the peak luminance, nits.</summary>
internal readonly record struct OutputTarget(OutputTransform Transform, float SdrWhiteNits, float MaxNits)
{
    public static OutputTarget Sdr => new(OutputTransform.SdrGamma, OutputTransforms.ReferenceWhiteNits, OutputTransforms.ReferenceWhiteNits);

    public bool Hdr => Transform != OutputTransform.SdrGamma;
}

/// <summary>A swap chain's DXGI format, DXGI_COLOR_SPACE_TYPE (SetColorSpace1) and the transform drawing into it.</summary>
internal readonly record struct SwapChainColor(uint Format, int ColorSpace, OutputTransform Transform);

internal static class PresentPolicy
{
    /// <summary>DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R10G10B10A2_UNORM.</summary>
    public const uint FormatBgra8 = 87, FormatRgba16Float = 10, FormatRgb10A2 = 24;

    /// <summary>DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709, _RGB_FULL_G10_NONE_P709 (scRGB), _RGB_FULL_G2084_NONE_P2020 (HDR10).</summary>
    public const int ColorSpaceSrgb = 0, ColorSpaceScRgb = 1, ColorSpaceHdr10 = 12;

    /// <summary>DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING and DXGI_PRESENT_ALLOW_TEARING.</summary>
    public const uint SwapChainAllowTearing = 2048, PresentAllowTearing = 0x200;

    /// <summary>Flip-model buffers of the worker's swap chain.</summary>
    public const int BufferCount = 2;

    /// <summary>User decision (Pass 6.0A5): fullscreen VRR tearing is on unless the user turns it off.</summary>
    public const bool TearingByDefault = true;

    /// <summary>The swap chain's creation flags: ALLOW_TEARING whenever the system supports it (a later present may then tear).</summary>
    public static uint SwapChainFlags(bool tearingSupported) => tearingSupported ? SwapChainAllowTearing : 0;

    /// <summary>Present1's sync interval and flags: tearing at content rate only when fullscreen, allowed and supported; vsync otherwise.</summary>
    public static (uint SyncInterval, uint Flags) PresentArgs(PresentRequest request, bool tearingSupported) =>
        tearingSupported && (request & (PresentRequest.Fullscreen | PresentRequest.AllowTearing)) == (PresentRequest.Fullscreen | PresentRequest.AllowTearing)
            ? (0u, PresentAllowTearing)
            : (1u, 0u);

    /// <summary>The mode presents with <paramref name="request"/> run in once a composition swap chain is bound.</summary>
    public static PresentMode ModeFor(PresentRequest request, bool tearingSupported) =>
        (request & PresentRequest.Composition) == 0 ? PresentMode.EditorCopy
        : PresentArgs(request, tearingSupported).Flags != 0 ? PresentMode.CompositionTearing
        : PresentMode.Composition;

    /// <summary>The swap chain's color: FP16 scRGB on an HDR monitor (10-bit HDR10 where scRGB is refused), BGRA8 sRGB otherwise.</summary>
    public static SwapChainColor ColorFor(bool hdrAllowed, bool advancedColor, bool scRgbSupported, bool hdr10Supported) =>
        !hdrAllowed || !advancedColor ? new(FormatBgra8, ColorSpaceSrgb, OutputTransform.SdrGamma)
        : scRgbSupported ? new(FormatRgba16Float, ColorSpaceScRgb, OutputTransform.ScRgbLinear)
        : hdr10Supported ? new(FormatRgb10A2, ColorSpaceHdr10, OutputTransform.Pq)
        : new(FormatBgra8, ColorSpaceSrgb, OutputTransform.SdrGamma);
}

internal static class OutputTransforms
{
    /// <summary>scRGB 1.0 (and SDR white when the monitor's level is unknown).</summary>
    public const float ReferenceWhiteNits = 80;

    /// <summary>ST 2084's peak, and BT.2408's HDR reference white (SDR white in PQ / HLG exports).</summary>
    public const float PqPeakNits = 10000, HdrReferenceWhiteNits = 203;

    /// <summary>
    /// PSFinal's Params3: (transform, SDR white in the transform's units, peak nits, 0). Zero for SdrGamma, so PSFinal draws exactly what
    /// it drew before 6.0A5; ScRgbLinear's white is SdrWhiteNits / 80, Pq's SdrWhiteNits / 10,000, Hlg's SdrWhiteNits / MaxNits.
    /// </summary>
    public static Vector4 FinalConstants(in OutputTarget target)
    {
        var white = Math.Max(target.SdrWhiteNits, 1);
        var peak = Math.Max(target.MaxNits, white);
        return target.Transform switch
        {
            OutputTransform.ScRgbLinear => new Vector4(1, white / ReferenceWhiteNits, peak, 0),
            OutputTransform.Pq => new Vector4(2, white / PqPeakNits, peak, 0),
            OutputTransform.Hlg => new Vector4(3, white / peak, peak, 0),
            _ => new Vector4(0, 0, 0, 0),
        };
    }

    /// <summary>An export's transform: HDR (P010) follows the project's ColorSpace, never the display (user decision, Pass 6.0A5).</summary>
    public static OutputTarget ForExport(ProjectColorSpace colorSpace) => colorSpace switch
    {
        ProjectColorSpace.HdrPq => new(OutputTransform.Pq, HdrReferenceWhiteNits, PqPeakNits),
        ProjectColorSpace.Hlg => new(OutputTransform.Hlg, HdrReferenceWhiteNits, 1000),
        _ => OutputTarget.Sdr,
    };

    /// <summary>A player frame's transform on a swap chain of <paramref name="color"/> for the monitor in <paramref name="display"/>.</summary>
    public static OutputTarget ForDisplay(in SwapChainColor color, in DisplayState display) => color.Transform == OutputTransform.SdrGamma
        ? OutputTarget.Sdr
        : new(color.Transform, display.SdrWhiteNits > 0 ? display.SdrWhiteNits : ReferenceWhiteNits, display.MaxNits > 0 ? display.MaxNits : 1000);
}

/// <summary>D3D12 Video motion estimation (Smooth Slow-Mo, Motion Blur): the estimator's fixed choices.</summary>
internal static class MotionEstimation
{
    /// <summary>D3D12_VIDEO_MOTION_ESTIMATOR_SEARCH_BLOCK_SIZE_8X8: one vector per 8 x 8 block.</summary>
    public const int BlockSize = 8;

    /// <summary>D3D12_VIDEO_MOTION_ESTIMATOR_VECTOR_PRECISION_QUARTER_PEL: vectors in quarter pixels.</summary>
    public const int SubPixels = 4;

    /// <summary>DXGI_FORMAT_R16G16_SINT: ResolveMotionVectorHeap's output texture.</summary>
    public const uint ResolvedFormat = 38;

    /// <summary>The estimator's input: NV12 (DXGI_FORMAT_NV12).</summary>
    public const uint InputFormat = 103;
}

/// <summary>GpuNativeBreadcrumbs operation names of the 6.0A5 native calls (Enter / EnterHot around each).</summary>
internal static class NativeCallNames
{
    public const string DecodeFrame1 = "ID3D12VideoDecodeCommandList1::DecodeFrame1";
    public const string EstimateMotion = "ID3D12VideoEncodeCommandList::EstimateMotion";
    public const string ResolveMotionVectorHeap = "ID3D12VideoEncodeCommandList::ResolveMotionVectorHeap";
    public const string CreateSwapChainForCompositionSurfaceHandle = "IDXGIFactoryMedia::CreateSwapChainForCompositionSurfaceHandle";
    public const string SetColorSpace1 = "IDXGISwapChain3::SetColorSpace1";
    public const string Present1 = "IDXGISwapChain1::Present1";
    public const string OpenExistingHeapFromFileMapping = "ID3D12Device3::OpenExistingHeapFromFileMapping";

    public static IReadOnlyList<string> All { get; } =
        [DecodeFrame1, EstimateMotion, ResolveMotionVectorHeap, CreateSwapChainForCompositionSurfaceHandle, SetColorSpace1, Present1, OpenExistingHeapFromFileMapping];
}
