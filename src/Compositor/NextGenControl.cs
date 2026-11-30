using System.Runtime.CompilerServices;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 (W0 contract): the control-block words of the readback ring, worker-owned presentation and capabilities -----
//
// Free control space after the output slot fences (OutputSlotFences: 1680 + 8 x OutputRing) and before ScopesRequested (2044), addressed
// by raw offset as OutputSlotFences is (no ControlBlock field: the shared layout keeps its size and every existing offset). The
// wave-contract-6-0a5-c-control-space golden checks that no ControlBlock field and no slot fence overlaps a word here, and that each
// round-trips alone. Who writes each word is in its comment; every other side only reads it.

/// <summary>The 6.0A5 paths the worker found on its device (or-ed in as each is probed), each with its own fallback when absent.</summary>
[Flags]
internal enum NextGenCapability
{
    None = 0,

    /// <summary>Native D3D12 Video AV1 Profile 0 decode (else MfVideoDecoder).</summary>
    Av1Decode = 0x1,

    /// <summary>Native D3D12 Video VP9 Profile 0 decode (else MfVideoDecoder).</summary>
    Vp9Decode = 0x2,

    /// <summary>Native D3D12 Video VP9 Profile 2 (10-bit) decode.</summary>
    Vp9Profile2 = 0x4,

    /// <summary>ID3D12VideoEncodeCommandList::EstimateMotion (else the shader flow solve).</summary>
    EstimateMotion = 0x10,

    /// <summary>ID3D12Device3::OpenExistingHeapFromFileMapping opened the readback section (else Packed CPU copies).</summary>
    HeapFromFileMapping = 0x20,

    /// <summary>IDXGIFactoryMedia::CreateSwapChainForCompositionSurfaceHandle (else the editor-side present path).</summary>
    CompositionSwapChain = 0x40,

    /// <summary>DXGI_FEATURE_PRESENT_ALLOW_TEARING (fullscreen VRR).</summary>
    Tearing = 0x80,

    /// <summary>An FP16 scRGB swap chain (DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709).</summary>
    HdrScRgb = 0x100,

    /// <summary>A 10-bit HDR10 swap chain (DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020).</summary>
    Hdr10 = 0x200,

    FusedLook = 0x1000,
    FusedSpatial = 0x2000,
    FusedSpdGlow = 0x4000,
    FusedSparseOver = 0x8000,
}

/// <summary>The viewport monitor's color state, published by the editor (GpuViewport) for the worker's swap chain.</summary>
internal readonly record struct DisplayState(bool AdvancedColor, float MaxNits, float SdrWhiteNits);

internal static class NextGenControl
{
    /// <summary>The words' range, [SpaceStart, SpaceEnd): after the output slot fences, before ScopesRequested.</summary>
    public const int SpaceStart = 1712, SpaceEnd = 1848;

    // ----- Readback ring (B4; written by the worker, CompositorWorker.Readback.cs) -----

    /// <summary>long: the readback sequence section slot 0 / 1 holds (0: none; ReadbackRingControl).</summary>
    public const int ReadbackSequence0 = 1712, ReadbackSequence1 = 1720;

    /// <summary>int: the newest slot's luma (or BGRA) row pitch, and its chroma row pitch, in bytes.</summary>
    public const int ReadbackPitch = 1728, ReadbackChromaPitch = 1732;

    /// <summary>long: the chroma plane's offset from its slot's start.</summary>
    public const int ReadbackChromaOffset = 1736;

    /// <summary>int: ReadbackDelivery of the newest slot (0 with both sequences 0: the pre-6.0A5 single packed frame at offset 0).</summary>
    public const int ReadbackDelivery = 1744;

    /// <summary>int: the slot the newest ControlBlock.ReadbackSequence names.</summary>
    public const int ReadbackLatestSlot = 1748;

    /// <summary>long: the slot stride in the section (ReadbackFrameLayout.SlotBytes).</summary>
    public const int ReadbackSlotBytes = 1752;

    // ----- Worker-owned presentation (C) -----

    /// <summary>long: the DirectComposition surface handle, valid in the worker (the editor duplicates it in; 0: none, editor-side present).</summary>
    public const int PresentSurface = 1760;

    /// <summary>int: raised by the editor with every new surface handle (after PresentSurface is written).</summary>
    public const int PresentSurfaceGeneration = 1768;

    /// <summary>int: PresentRequest flags (editor).</summary>
    public const int PresentRequestFlags = 1772;

    /// <summary>int: the swap-chain buffer size the editor asks, physical pixels (editor).</summary>
    public const int PresentWidth = 1776, PresentHeight = 1780;

    /// <summary>int: PresentMode now in use (worker).</summary>
    public const int PresentActiveMode = 1784;

    /// <summary>int: the swap chain's DXGI_COLOR_SPACE_TYPE (worker).</summary>
    public const int PresentColorSpace = 1788;

    /// <summary>int: the surface generation the worker's swap chain is bound to (worker; the editor shows the surface once it matches).</summary>
    public const int PresentBoundGeneration = 1792;

    /// <summary>float: the viewport monitor's peak luminance and SDR white level, nits (editor; 0: unknown, 80).</summary>
    public const int DisplayMaxNits = 1796, DisplaySdrWhiteNits = 1800;

    /// <summary>int: 1 while the viewport monitor is in advanced color (HDR) mode (editor).</summary>
    public const int DisplayAdvancedColor = 1804;

    /// <summary>long: frames presented on the worker's swap chain (worker).</summary>
    public const int PresentedFrames = 1808;

    /// <summary>int: failed swap-chain makes or presents, each a fall back to the editor-side present (worker).</summary>
    public const int PresentFailures = 1816;

    /// <summary>int: the content cadence presented under VRR, millihertz (worker; 0: the display's rate).</summary>
    public const int ContentRateMilliHz = 1820;

    // ----- Capabilities -----

    /// <summary>int: NextGenCapability bits (worker; or-ed in as each path is probed).</summary>
    public const int Capabilities = 1824;

    /// <summary>int: 1 once the worker's after-Frame-1 probe has published (decode bits may still arrive later).</summary>
    public const int CapabilitiesProbed = 1828;

    /// <summary>
    /// int: the worker process the PresentSurface handle was duplicated into (editor, written with the handle under an odd
    /// PresentSurfaceGeneration, committed by the even one; 0: none). A worker binds or closes only a handle offered to its own process.
    /// </summary>
    public const int PresentSurfaceWorker = 1840;

    /// <summary>Every word: offset, size and name (the overlap golden).</summary>
    public static IReadOnlyList<(int Offset, int Size, string Name)> Words { get; } =
    [
        (ReadbackSequence0, 8, nameof(ReadbackSequence0)), (ReadbackSequence1, 8, nameof(ReadbackSequence1)),
        (ReadbackPitch, 4, nameof(ReadbackPitch)), (ReadbackChromaPitch, 4, nameof(ReadbackChromaPitch)),
        (ReadbackChromaOffset, 8, nameof(ReadbackChromaOffset)), (ReadbackDelivery, 4, nameof(ReadbackDelivery)),
        (ReadbackLatestSlot, 4, nameof(ReadbackLatestSlot)), (ReadbackSlotBytes, 8, nameof(ReadbackSlotBytes)),
        (PresentSurface, 8, nameof(PresentSurface)), (PresentSurfaceGeneration, 4, nameof(PresentSurfaceGeneration)),
        (PresentRequestFlags, 4, nameof(PresentRequestFlags)), (PresentWidth, 4, nameof(PresentWidth)), (PresentHeight, 4, nameof(PresentHeight)),
        (PresentActiveMode, 4, nameof(PresentActiveMode)), (PresentColorSpace, 4, nameof(PresentColorSpace)),
        (PresentBoundGeneration, 4, nameof(PresentBoundGeneration)), (DisplayMaxNits, 4, nameof(DisplayMaxNits)),
        (DisplaySdrWhiteNits, 4, nameof(DisplaySdrWhiteNits)), (DisplayAdvancedColor, 4, nameof(DisplayAdvancedColor)),
        (PresentedFrames, 8, nameof(PresentedFrames)), (PresentFailures, 4, nameof(PresentFailures)),
        (ContentRateMilliHz, 4, nameof(ContentRateMilliHz)), (Capabilities, 4, nameof(Capabilities)), (CapabilitiesProbed, 4, nameof(CapabilitiesProbed)),
        (PresentSurfaceWorker, 4, nameof(PresentSurfaceWorker)),
    ];

    public static ref int Int(ref ControlBlock control, int offset)
    {
        switch (offset)
        {
            case ReadbackPitch: return ref control.NextGen.ReadbackPitch;
            case ReadbackChromaPitch: return ref control.NextGen.ReadbackChromaPitch;
            case ReadbackDelivery: return ref control.NextGen.ReadbackDelivery;
            case ReadbackLatestSlot: return ref control.NextGen.ReadbackLatestSlot;
            case PresentSurfaceGeneration: return ref control.NextGen.PresentSurfaceGeneration;
            case PresentRequestFlags: return ref control.NextGen.PresentRequestFlags;
            case PresentWidth: return ref control.NextGen.PresentWidth;
            case PresentHeight: return ref control.NextGen.PresentHeight;
            case PresentActiveMode: return ref control.NextGen.PresentActiveMode;
            case PresentColorSpace: return ref control.NextGen.PresentColorSpace;
            case PresentBoundGeneration: return ref control.NextGen.PresentBoundGeneration;
            case DisplayMaxNits: return ref Unsafe.As<float, int>(ref control.NextGen.DisplayMaxNits);
            case DisplaySdrWhiteNits: return ref Unsafe.As<float, int>(ref control.NextGen.DisplaySdrWhiteNits);
            case DisplayAdvancedColor: return ref control.NextGen.DisplayAdvancedColor;
            case PresentFailures: return ref control.NextGen.PresentFailures;
            case ContentRateMilliHz: return ref control.NextGen.ContentRateMilliHz;
            case Capabilities: return ref control.NextGen.Capabilities;
            case CapabilitiesProbed: return ref control.NextGen.CapabilitiesProbed;
            case PresentSurfaceWorker: return ref control.NextGen.PresentSurfaceWorker;
            default: throw new ArgumentOutOfRangeException(nameof(offset), offset, "Outside the 6.0A5 int control words");
        }
    }

    public static ref long Long(ref ControlBlock control, int offset)
    {
        switch (offset)
        {
            case ReadbackSequence0: return ref control.NextGen.ReadbackSequence0;
            case ReadbackSequence1: return ref control.NextGen.ReadbackSequence1;
            case ReadbackChromaOffset: return ref control.NextGen.ReadbackChromaOffset;
            case ReadbackSlotBytes: return ref control.NextGen.ReadbackSlotBytes;
            case PresentSurface: return ref control.NextGen.PresentSurface;
            case PresentedFrames: return ref control.NextGen.PresentedFrames;
            case ReadbackRingControl.ConsumedOffset: return ref control.NextGen.ReadbackConsumedThrough;
            default: throw new ArgumentOutOfRangeException(nameof(offset), offset, "Outside the 6.0A5 long control words");
        }
    }

    public static ref float Float(ref ControlBlock control, int offset)
    {
        switch (offset)
        {
            case DisplayMaxNits: return ref control.NextGen.DisplayMaxNits;
            case DisplaySdrWhiteNits: return ref control.NextGen.DisplaySdrWhiteNits;
            default: throw new ArgumentOutOfRangeException(nameof(offset), offset, "Outside the 6.0A5 float control words");
        }
    }

    /// <summary>Ors <paramref name="found"/> into the published capabilities (any thread).</summary>
    public static void Publish(ref ControlBlock control, NextGenCapability found) => Interlocked.Or(ref control.NextGen.Capabilities, (int)found);

    public static NextGenCapability Found(ref ControlBlock control) => (NextGenCapability)Volatile.Read(ref control.NextGen.Capabilities);

    /// <summary>The editor's last published monitor state (SDR white 80 nits when unknown).</summary>
    public static DisplayState Display(ref ControlBlock control)
    {
        var white = Volatile.Read(ref control.NextGen.DisplaySdrWhiteNits);
        return new(Volatile.Read(ref control.NextGen.DisplayAdvancedColor) != 0, Volatile.Read(ref control.NextGen.DisplayMaxNits), white > 0 ? white : 80);
    }

    /// <summary>A starting worker's words: no capability, no ring slot, no bound swap chain (a restarted worker never inherits them).</summary>
    public static void ResetWorkerWords(ref ControlBlock control)
    {
        // F16: an offer left for a previous worker (its handle was duplicated into that process) is withdrawn; the editor offers anew.
        Volatile.Write(ref control.NextGen.ReadbackSequence0, 0);
        Volatile.Write(ref control.NextGen.ReadbackSequence1, 0);
        Volatile.Write(ref control.NextGen.ReadbackChromaOffset, 0);
        Volatile.Write(ref control.NextGen.ReadbackSlotBytes, 0);
        Volatile.Write(ref control.NextGen.PresentedFrames, 0);
        Volatile.Write(ref control.NextGen.PresentSurface, 0);
        Volatile.Write(ref control.NextGen.ReadbackPitch, 0);
        Volatile.Write(ref control.NextGen.ReadbackChromaPitch, 0);
        Volatile.Write(ref control.NextGen.ReadbackDelivery, 0);
        Volatile.Write(ref control.NextGen.ReadbackLatestSlot, 0);
        Volatile.Write(ref control.NextGen.PresentActiveMode, 0);
        Volatile.Write(ref control.NextGen.PresentColorSpace, 0);
        Volatile.Write(ref control.NextGen.PresentBoundGeneration, 0);
        Volatile.Write(ref control.NextGen.PresentFailures, 0);
        Volatile.Write(ref control.NextGen.ContentRateMilliHz, 0);
        Volatile.Write(ref control.NextGen.Capabilities, 0);
        Volatile.Write(ref control.NextGen.CapabilitiesProbed, 0);
        Volatile.Write(ref control.NextGen.PresentSurfaceWorker, 0);
        ReadbackRingControl.Reset(ref control); // F1: the serial path's completion sequence too, never read as this worker's frame
    }
}
