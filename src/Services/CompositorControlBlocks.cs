using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HandPegApp.Services;

/// <summary>
/// Pass 6.1.2C: typed nested struct for the output ring's per-slot fence values at <see cref="ControlBlock"/> offset 1680..1703
/// (24 bytes; replaces manual <c>Unsafe.AddByteOffset</c> arithmetic in <see cref="OutputSlotFences"/> while preserving exact offsets).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = StructSize)]
public struct OutputSlotFencesBlock
{
    public const int BaseOffset = 1680;
    public const int StructSize = 24;

    [FieldOffset(0)] public long Slot0;
    [FieldOffset(8)] public long Slot1;
    [FieldOffset(16)] public long Slot2;

    /// <summary>Typed reference to slot <paramref name="slot"/>'s fence value (clamped to [0, OutputRing - 1]).</summary>
    public static ref long SlotRef(ref OutputSlotFencesBlock block, int slot)
    {
        switch (Math.Clamp(slot, 0, CompositorProtocol.OutputRing - 1))
        {
            case 0: return ref block.Slot0;
            case 1: return ref block.Slot1;
            default: return ref block.Slot2;
        }
    }
}

/// <summary>
/// Pass 6.1.2C: typed nested struct for the 6.0A5 readback ring, worker-owned presentation, and capability words at
/// <see cref="ControlBlock"/> offset 1712..1847 (136 bytes; exact binary match with <c>NextGenControl</c> and <c>ReadbackRingControl</c>).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = StructSize)]
public struct NextGenControlBlock
{
    public const int BaseOffset = 1712;
    public const int StructSize = 136;

    // Readback ring (1712..1759)
    [FieldOffset(0)] public long ReadbackSequence0;         // 1712
    [FieldOffset(8)] public long ReadbackSequence1;         // 1720
    [FieldOffset(16)] public int ReadbackPitch;             // 1728
    [FieldOffset(20)] public int ReadbackChromaPitch;       // 1732
    [FieldOffset(24)] public long ReadbackChromaOffset;     // 1736
    [FieldOffset(32)] public int ReadbackDelivery;          // 1744
    [FieldOffset(36)] public int ReadbackLatestSlot;        // 1748
    [FieldOffset(40)] public long ReadbackSlotBytes;        // 1752

    // Worker-owned presentation (1760..1823)
    [FieldOffset(48)] public long PresentSurface;           // 1760
    [FieldOffset(56)] public int PresentSurfaceGeneration;  // 1768
    [FieldOffset(60)] public int PresentRequestFlags;       // 1772
    [FieldOffset(64)] public int PresentWidth;              // 1776
    [FieldOffset(68)] public int PresentHeight;             // 1780
    [FieldOffset(72)] public int PresentActiveMode;         // 1784
    [FieldOffset(76)] public int PresentColorSpace;         // 1788
    [FieldOffset(80)] public int PresentBoundGeneration;    // 1792
    [FieldOffset(84)] public float DisplayMaxNits;          // 1796
    [FieldOffset(88)] public float DisplaySdrWhiteNits;     // 1800
    [FieldOffset(92)] public int DisplayAdvancedColor;      // 1804
    [FieldOffset(96)] public long PresentedFrames;          // 1808
    [FieldOffset(104)] public int PresentFailures;          // 1816
    [FieldOffset(108)] public int ContentRateMilliHz;       // 1820

    // Capabilities & readback watermark (1824..1847)
    [FieldOffset(112)] public int Capabilities;             // 1824
    [FieldOffset(116)] public int CapabilitiesProbed;       // 1828
    [FieldOffset(120)] public long ReadbackConsumedThrough; // 1832 (ReadbackRingControl.ConsumedOffset)
    [FieldOffset(128)] public int PresentSurfaceWorker;     // 1840
}

/// <summary>
/// Pass 6.1.2C: typed nested struct for the 6.0B2 multi-GPU &amp; scrub-turbo control words at <see cref="ControlBlock"/> offset
/// 1848..1951 (104 bytes; exact binary match with <c>MultiGpuControl</c>).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = StructSize)]
public struct MultiGpuControlBlock
{
    public const int BaseOffset = 1848;
    public const int StructSize = 104;

    [FieldOffset(0)] public long CrossAdapterFrames;    // 1848
    [FieldOffset(8)] public long SecondaryLuid;         // 1856
    [FieldOffset(16)] public long KeyframeScrubFrames;  // 1864
    [FieldOffset(24)] public long OccludedSkips;        // 1872
    [FieldOffset(32)] public long DownscaledDecodes;    // 1880
    [FieldOffset(40)] public int CrossAdapterModeWord;  // 1888
    [FieldOffset(44)] public int CrossAdapterFallbacks; // 1892
    [FieldOffset(48)] public int MultiGpuEnable;        // 1896
    [FieldOffset(52)] public int TurboDisable;          // 1900
    [FieldOffset(56)] public int TurboState;            // 1904
    [FieldOffset(60)] public int ScrubDwellMs;          // 1908
    [FieldOffset(64)] public int OccludedBelow;         // 1912
    [FieldOffset(68)] public int DecodeLanesOverride;   // 1916
    [FieldOffset(72)] public int DecodeLanesActive;     // 1920
    [FieldOffset(76)] public float ScrubVelocity;       // 1924
    [FieldOffset(80)] public int FallbackWord;          // 1928
    [FieldOffset(84)] public int WorkerRoleWord;        // 1932
    [FieldOffset(88)] public long EncoderLuid;          // 1936
    [FieldOffset(96)] public long EncoderPinLuid;       // 1944
}

/// <summary>
/// Startup &amp; test layout assertions for <see cref="ControlBlock"/>'s typed nested blocks (<see cref="OutputSlotFencesBlock"/>,
/// <see cref="NextGenControlBlock"/>, <see cref="MultiGpuControlBlock"/>), invoked from <see cref="SharedLayout.Verify"/>.
/// </summary>
public static class ControlBlockLayout
{
    public static void Verify(List<string> problems)
    {
        CheckSize<ControlBlock>(nameof(ControlBlock), CompositorProtocol.ControlBytes, problems);
        CheckSize<OutputSlotFencesBlock>(nameof(OutputSlotFencesBlock), OutputSlotFencesBlock.StructSize, problems);
        CheckSize<NextGenControlBlock>(nameof(NextGenControlBlock), NextGenControlBlock.StructSize, problems);
        CheckSize<MultiGpuControlBlock>(nameof(MultiGpuControlBlock), MultiGpuControlBlock.StructSize, problems);

        CheckOffset<ControlBlock>(nameof(ControlBlock.SlotFences), OutputSlotFencesBlock.BaseOffset, problems);
        CheckOffset<ControlBlock>(nameof(ControlBlock.NextGen), NextGenControlBlock.BaseOffset, problems);
        CheckOffset<ControlBlock>(nameof(ControlBlock.MultiGpu), MultiGpuControlBlock.BaseOffset, problems);
        CheckOffset<ControlBlock>(nameof(ControlBlock.ScopesRequested), 2044, problems);

        // OutputSlotFencesBlock (1680..1703)
        CheckNestedOffset<OutputSlotFencesBlock>(OutputSlotFencesBlock.BaseOffset, nameof(OutputSlotFencesBlock.Slot0), 1680, problems);
        CheckNestedOffset<OutputSlotFencesBlock>(OutputSlotFencesBlock.BaseOffset, nameof(OutputSlotFencesBlock.Slot1), 1688, problems);
        CheckNestedOffset<OutputSlotFencesBlock>(OutputSlotFencesBlock.BaseOffset, nameof(OutputSlotFencesBlock.Slot2), 1696, problems);

        // NextGenControlBlock (1712..1847)
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.ReadbackSequence0), 1712, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.ReadbackSequence1), 1720, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.ReadbackPitch), 1728, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.ReadbackChromaPitch), 1732, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.ReadbackChromaOffset), 1736, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.ReadbackDelivery), 1744, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.ReadbackLatestSlot), 1748, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.ReadbackSlotBytes), 1752, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.PresentSurface), 1760, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.PresentSurfaceGeneration), 1768, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.PresentRequestFlags), 1772, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.PresentWidth), 1776, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.PresentHeight), 1780, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.PresentActiveMode), 1784, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.PresentColorSpace), 1788, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.PresentBoundGeneration), 1792, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.DisplayMaxNits), 1796, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.DisplaySdrWhiteNits), 1800, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.DisplayAdvancedColor), 1804, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.PresentedFrames), 1808, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.PresentFailures), 1816, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.ContentRateMilliHz), 1820, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.Capabilities), 1824, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.CapabilitiesProbed), 1828, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.ReadbackConsumedThrough), 1832, problems);
        CheckNestedOffset<NextGenControlBlock>(NextGenControlBlock.BaseOffset, nameof(NextGenControlBlock.PresentSurfaceWorker), 1840, problems);

        // MultiGpuControlBlock (1848..1951)
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.CrossAdapterFrames), 1848, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.SecondaryLuid), 1856, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.KeyframeScrubFrames), 1864, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.OccludedSkips), 1872, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.DownscaledDecodes), 1880, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.CrossAdapterModeWord), 1888, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.CrossAdapterFallbacks), 1892, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.MultiGpuEnable), 1896, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.TurboDisable), 1900, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.TurboState), 1904, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.ScrubDwellMs), 1908, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.OccludedBelow), 1912, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.DecodeLanesOverride), 1916, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.DecodeLanesActive), 1920, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.ScrubVelocity), 1924, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.FallbackWord), 1928, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.WorkerRoleWord), 1932, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.EncoderLuid), 1936, problems);
        CheckNestedOffset<MultiGpuControlBlock>(MultiGpuControlBlock.BaseOffset, nameof(MultiGpuControlBlock.EncoderPinLuid), 1944, problems);
    }

    private static void CheckSize<T>(string name, int expected, List<string> problems) where T : unmanaged
    {
        var actual = Unsafe.SizeOf<T>();
        if (actual != expected)
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"{name} size {actual} != {expected}"));
    }

    private static void CheckOffset<T>(string field, int expected, List<string> problems) where T : unmanaged
    {
        var actual = (int)Marshal.OffsetOf<T>(field);
        if (actual != expected)
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"{typeof(T).Name}.{field} offset {actual} != {expected}"));
    }

    private static void CheckNestedOffset<T>(int baseOffset, string field, int expectedAbsolute, List<string> problems) where T : unmanaged
    {
        var actual = baseOffset + (int)Marshal.OffsetOf<T>(field);
        if (actual != expectedAbsolute)
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"{typeof(T).Name}.{field} absolute offset {actual} != {expectedAbsolute}"));
    }
}
