using System.Globalization;
using System.Runtime.InteropServices;

namespace HandPegApp.Services;

/// <summary>One graphics card, as Direct3D numbers it: the number is what FFmpeg's -hwaccel_device takes.</summary>
public sealed record GpuAdapter(int Index, string Name)
{
    /// <summary>The choice that leaves it to FFmpeg: whichever card and decoder it finds first.</summary>
    public static GpuAdapter Automatic { get; } = new(-1, "Automatic");

    /// <summary>The PCI vendor: 0x10DE NVIDIA, 0x1002 AMD, 0x8086 Intel.</summary>
    public uint VendorId { get; init; }

    public uint DeviceId { get; init; }

    /// <summary>Driver version in Windows format (e.g. 31.0.24033.1003); empty when unreadable.</summary>
    public string DriverVersion { get; init; } = "";

    /// <summary>Its own video memory in MB (DXGI's DedicatedVideoMemory); 0 for a card that shares the computer's.</summary>
    public long DedicatedVideoMemoryMb { get; init; }

    /// <summary>DXGI adapter LUID (low and high parts packed into a long), used to filter MFTEnum2.</summary>
    public long Luid { get; init; }

    /// <summary>System memory it may share, MB (DXGI's SharedSystemMemory); 0 when unknown.</summary>
    public long SharedSystemMemoryMb { get; init; }

    /// <summary>
    /// Pass 6.0B2: integrated / unified memory (DXCore's IsIntegrated, else MemoryTier's DXGI heuristic), so a Ryzen BIOS carve-out of 4-8 GB
    /// never ranks as a discrete card; null when unknown (the pool then reads a small carve-out as integrated).
    /// </summary>
    public bool? Integrated { get; init; }

    public bool IsNvidia => VendorId == 0x10DE;

    public bool IsAmd => VendorId == 0x1002;

    public bool IsIntel => VendorId == 0x8086;

    /// <summary>True for Qualcomm Adreno: PCI vendor 0x5143, 'QCOM' (Windows on ARM), or a matching name.</summary>
    public bool IsQualcomm => VendorId is 0x5143 or 0x4D4F4351
                              || Name.Contains("Qualcomm", StringComparison.OrdinalIgnoreCase) || Name.Contains("Adreno", StringComparison.OrdinalIgnoreCase);

    public string Display => Index < 0 ? Name : string.Create(CultureInfo.InvariantCulture, $"{Index}: {Name}");

    public override string ToString() => Display;
}

/// <summary>
/// GPU adapters enumerated via DXGI (no managed API); DXGI order matches FFmpeg's D3D11 device indices.
/// </summary>
public static partial class GpuAdapters
{
    /// <summary>One DXGI enumeration snapshot: adapters plus WARP index, published atomically.</summary>
    private sealed record Listing(IReadOnlyList<GpuAdapter> Adapters, int? WarpIndex);

    private static Listing? _listing;
    private static readonly Lock ListGate = new();

    /// <summary>
    /// Lazily enumerated once under a lock (concurrent post-Frame-1 callers wait; enumeration loads drivers, up to 250 ms). A single
    /// reference keeps adapters and WARP index consistent. Failed enumerations are not cached.
    /// </summary>
    private static Listing Listed => Volatile.Read(ref _listing) ?? ListOnce();

    private static Listing ListOnce()
    {
        lock (ListGate)
        {
            if (Volatile.Read(ref _listing) is { } listed)
                return listed;
            var made = Enumerate();
            Volatile.Write(ref _listing, made);
            return made;
        }
    }

    /// <summary>Every card that can decode, in DXGI's order. Empty when DXGI could not be asked.</summary>
    public static IReadOnlyList<GpuAdapter> All => Listed.Adapters;

    /// <summary>
    /// True once <see cref="All"/> has enumerated; callers that must not trigger enumeration check this first (pre-Frame-1 encoder logic).
    /// </summary>
    public static bool IsListed => Volatile.Read(ref _listing) is not null;

    /// <summary>
    /// Test hook: overrides the listing (null = not yet listed) until disposed, which restores the original (WARP index included).
    /// <see cref="SetListingForTests"/> changes it within the scope.
    /// </summary>
    internal static IDisposable ListingForTests(IReadOnlyList<GpuAdapter>? cards)
    {
        var kept = Volatile.Read(ref _listing);
        SetListingForTests(cards);
        return new ListingRestore(kept);
    }

    /// <summary>Replaces the listing inside a <see cref="ListingForTests"/> scope.</summary>
    internal static void SetListingForTests(IReadOnlyList<GpuAdapter>? cards) => Volatile.Write(ref _listing, cards is null ? null : new Listing(cards, null));

    private sealed class ListingRestore(Listing? kept) : IDisposable
    {
        public void Dispose() => Volatile.Write(ref _listing, kept);
    }

    /// <summary>True when an Adreno is present (reachable via MF encoders; see EncoderOption.FromHardwareName).</summary>
    public static bool HasQualcommAdreno => All.Any(a => a.IsQualcomm);

    /// <summary>
    /// DXGI index of WARP ("Microsoft Basic Render Driver", excluded from <see cref="All"/>), the GPU preview's last-resort fallback
    /// (MainWindow.OnGpuFailed). Null when absent.
    /// </summary>
    public static int? WarpIndex => Listed.WarpIndex;

    // (The legacy "-hwaccel auto" DecodeArguments was removed with the hardware-decoding switch.)

    /// <summary>
    /// DXGI index of the compositor's adapter as reported by its worker (GpuPreviewEngine); -1 until known. Defines Auto for background work.
    /// </summary>
    public static int CompositorIndex { get; set; } = -1;

    /// <summary>
    /// Compositor adapter: the Settings choice, else the worker-reported one (<see cref="CompositorIndex"/>, the high-performance GPU);
    /// null while unknown (an Auto worker then picks the high-performance GPU itself).
    /// </summary>
    public static GpuAdapter? CompositorAdapter
    {
        get
        {
            var chosen = AppSettings.Current.CompositorGpuAdapter;
            var index = chosen >= 0 && All.Any(a => a.Index == chosen) ? chosen : CompositorIndex;
            return index >= 0 ? All.FirstOrDefault(a => a.Index == index) : null;
        }
    }

    /// <summary>
    /// Adapter for background decode and proxy encode: the Settings choice; Auto means the compositor adapter
    /// (<see cref="CompositorAdapter"/>), never a secondary GPU on its own (strip workers on a secondary Intel Arc caused VIDEO_TDR_FAILURE
    /// 0x116). Null for CPU, or while the compositor adapter is unknown (strip workers then follow the Compositor GPU setting).
    /// </summary>
    public static GpuAdapter? BackgroundAdapter
    {
        get
        {
            var choice = AppSettings.Current.BackgroundGpu;
            if (choice == -2)
                return null;
            if (choice >= 0 && All.FirstOrDefault(a => a.Index == choice) is { } chosen)
                return chosen;

            // Pass 6.0B2 (b): with Multi-GPU strips opted in, GpuProgramStrip, the Overview Scrubber and hover previews run on the ranked
            // second GPU; off (the default) Auto stays the Compositor GPU (Section 8: the 0x116 TDR on a secondary Arc was an automatic choice).
            return Offloaded(OwnerOf(Compositor.GpuWorkload.Strips)) ?? CompositorAdapter;
        }
    }

    /// <summary>
    /// Adapter for timeline clip hardware decode (Settings "Decode GPU", <see cref="AppSettings.DecodeGpuAdapter"/>): the choice when it is
    /// listed; Auto, or a chosen card that is gone, means the compositor adapter (zero-copy decode on the compositor's own device), never a
    /// secondary GPU on its own (Section 8, as <see cref="BackgroundAdapter"/>). Null while the compositor adapter is unknown.
    /// </summary>
    public static GpuAdapter? DecodeAdapter
    {
        get
        {
            var choice = AppSettings.Current.DecodeGpuAdapter;
            if (choice >= 0 && All.FirstOrDefault(a => a.Index == choice) is { } chosen)
                return chosen;
            return CompositorAdapter;
        }
    }

    /// <summary>
    /// The LUID a role's D3D12 device is made on (Dx12DeviceOptions.Luid): the role's adapter as above, or 0 while unknown, which a D3D12
    /// worker reads as Windows' high-performance GPU (the compositor's own) and never as another card. Background's Processor Only is 0
    /// too (its callers decode on the CPU and make no device).
    /// </summary>
    public static long D3D12Luid(string role) => (role switch
    {
        HardwareRoles.Background => BackgroundAdapter,
        HardwareRoles.Decode => DecodeAdapter,
        _ => CompositorAdapter,
    })?.Luid ?? 0;

    /// <summary>True when the background adapter differs from the compositor adapter (by LUID; never DXGI index 0 by assumption).</summary>
    public static bool HasSeparateBackgroundCard =>
        BackgroundAdapter is { } card && (CompositorAdapter ?? PoolPrimary) is { } player && card.Luid != player.Luid;

    // ----- Pass 6.0B2: the opt-in N-GPU pool (Compositor.GpuPool, MultiGpuPolicy) -----

    // Cached ranked pool keyed by adapter list reference and primary selection (avoids repeated list/sort allocations per lookup).
    private static (IReadOnlyList<GpuAdapter> Adapters, int PrimaryIndex, long PrimaryLuid, Compositor.GpuPoolRanking Ranking)? _poolCache;

    /// <summary>
    /// The ranked pool: Tier 1 the compositor's adapter (else the discrete card with the most VRAM, never index 0 by assumption), Tier 2 the
    /// other discrete cards, Tier 3 integrated / unified-memory GPUs (opt-in only). Empty while DXGI could not be asked.
    /// </summary>
    internal static Compositor.GpuPoolRanking Pool
    {
        get
        {
            var adapters = All;
            var primary = CompositorAdapter;
            var index = primary?.Index ?? CompositorIndex;
            var luid = primary?.Luid ?? 0;
            if (_poolCache is { } kept && ReferenceEquals(kept.Adapters, adapters) && kept.PrimaryIndex == index && kept.PrimaryLuid == luid)
                return kept.Ranking;

            var candidates = new List<Compositor.GpuPoolCandidate>(adapters.Count);
            for (var i = 0; i < adapters.Count; i++)
            {
                var a = adapters[i];
                candidates.Add(Compositor.GpuPoolCandidate.Of(a, a.SharedSystemMemoryMb << 20, a.Integrated));
            }

            var ranking = Compositor.GpuPool.Rank(candidates, index, luid);
            _poolCache = (adapters, index, luid, ranking);
            return ranking;
        }
    }

    private static GpuAdapter? PoolPrimary => Pool.Primary is { } primary ? All.FirstOrDefault(a => a.Luid == primary.Adapter.Luid) : null;

    /// <summary>Free physical memory now (GlobalMemoryStatusEx AvailPhys), bytes; 0 when unknown (Tier 3 then never qualifies).</summary>
    public static long FreeSystemMemory => Compositor.SystemCommit.TryRead(out _, out _, out var available) ? available : 0;

    /// <summary>
    /// Who owns <paramref name="workload"/> under the Multi-GPU settings (master toggle, overrides, iGPU overflow, secondary): the Compositor
    /// GPU unless opted in (Section 8: every default keeps one fault domain). <paramref name="encoderVendor"/>: the Encoded Preview's encoder.
    /// </summary>
    internal static Compositor.GpuWorkloadOwner OwnerOf(Compositor.GpuWorkload workload, uint encoderVendor = 0) =>
        Compositor.MultiGpuPolicy.Resolve(workload, Compositor.MultiGpuChoice.From(AppSettings.Current), Pool, FreeSystemMemory, encoderVendor);

    /// <summary>The Settings readout: one line per workload naming its adapter and any fallback reason (Compositor.MultiGpuDiagnostics).</summary>
    public static IReadOnlyList<string> MultiGpuReadout(uint encoderVendor = 0)
    {
        var pool = Pool;
        return Compositor.MultiGpuDiagnostics.Lines(Compositor.MultiGpuChoice.From(AppSettings.Current), pool, FreeSystemMemory, encoderVendor,
            Compositor.AiBridge.AiWorkerHost.LiveAiOwner(pool)); // F19: where the AI worker actually runs, not the policy's preference
    }

    /// <summary>The listed adapter a workload owner names; null for the Compositor GPU or a card no longer listed.</summary>
    private static GpuAdapter? Offloaded(in Compositor.GpuWorkloadOwner owner)
    {
        if (!owner.Offloaded)
            return null;
        var luid = owner.Luid;
        return All.FirstOrDefault(a => a.Luid == luid);
    }

    /// <summary>
    /// Background decode options: D3D11 on the background adapter when <see cref="Compositor.VideoDecodePolicy"/> allows it (never on AMD,
    /// where a second process opening D3D11VA contends on VCN with the viewport worker); FFmpeg's default when unknown and no AMD card is
    /// present; none (CPU) when Settings says Processor Only or on AMD.
    /// </summary>
    public static IReadOnlyList<string> BackgroundDecodeArguments =>
        BackgroundDecodeArgumentsFor(AppSettings.Current.BackgroundGpu, BackgroundAdapter, All);

    internal static IReadOnlyList<string> BackgroundDecodeArgumentsFor(int backgroundGpuSetting, GpuAdapter? background, IReadOnlyList<GpuAdapter> all)
    {
        if (backgroundGpuSetting == -2)
            return [];
        if (background is { } card)
            return Compositor.VideoDecodePolicy.ForAdapter(card.VendorId, card.DeviceId).AllowBackgroundD3D11Va
                ? ["-hwaccel", "d3d11va", "-hwaccel_device", card.Index.ToString(CultureInfo.InvariantCulture)]
                : [];
        return all.Any(a => !Compositor.VideoDecodePolicy.ForAdapter(a.VendorId, a.DeviceId).AllowBackgroundD3D11Va)
            ? []
            : ["-hwaccel", "auto"];
    }

    /// <summary>
    /// First DXGI adapter of the encoder family's vendor (QSV/Intel, AMF/AMD, NVENC/NVIDIA) for the Live Encoded Preview; null if none.
    /// </summary>
    public static GpuAdapter? OfVendor(uint vendorId)
    {
        if (vendorId == 0)
            return null;

        // Pass 6.0B2: a discrete card of the vendor first (an Arc A310 over an Intel iGPU DXGI lists ahead of it), by the pool's ranking.
        foreach (var member in Pool.Members)
        {
            if (member.Adapter.VendorId == vendorId && All.FirstOrDefault(a => a.Luid == member.Adapter.Luid) is { } card)
                return card;
        }

        return All.FirstOrDefault(a => a.VendorId == vendorId);
    }

    /// <summary>Background tool thread option (Settings "Threads per background tool"); none for Auto.</summary>
    public static IReadOnlyList<string> BackgroundThreadArguments => AppSettings.Current.BackgroundToolThreads > 0
        ? ["-threads", Math.Clamp(AppSettings.Current.BackgroundToolThreads, 1, 64).ToString(CultureInfo.InvariantCulture)]
        : [];

    // IDXGIFactory1, made by the D3D12 bindings' CreateDXGIFactory2 (Compositor.Native.D3D12), which no D3D11 retirement touches.
    private static unsafe int CreateFactory(out IntPtr factory)
    {
        var id = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        nint made = 0;
        var hr = Compositor.Native.D3D12.CreateDXGIFactory2(0, &id, &made);
        factory = made;
        return hr;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdaptersDelegate(IntPtr factory, uint index, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDescDelegate(IntPtr adapter, IntPtr description);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CheckInterfaceSupportDelegate(IntPtr adapter, in Guid interfaceId, out long driverVersion);

    // Places in the COM method tables: IDXGIFactory::EnumAdapters, IDXGIAdapter::GetDesc and CheckInterfaceSupport.

    // CheckInterfaceSupport(IDXGIDevice) returns the UMD driver version (DXGI's only source; browsers use it too).
    private static readonly Guid DxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

    /// <summary>
    /// One-line adapter + driver fingerprint for change detection (e.g. the encoder probe cache).
    /// </summary>
    public static string Fingerprint => string.Join(";", All.Select(a => string.Create(CultureInfo.InvariantCulture, $"{a.VendorId:X4}:{a.DeviceId:X4}:{a.DriverVersion}")));

    // DXGI_ADAPTER_DESC: Description (128 UTF-16), VendorId, DeviceId, SubSysId, Revision, three SIZE_T memory sizes
    // (dedicated video, dedicated system, shared system), AdapterLuid.
    private const int DescriptionBytes = 256;
    private const int DedicatedVideoMemoryOffset = DescriptionBytes + 16;
    private const int LuidOffset = DedicatedVideoMemoryOffset + 24;
    private const int DescriptionSize = 320;

    // DXGI_ADAPTER_DESC1.Flags (after the LUID): DXGI_ADAPTER_FLAG_SOFTWARE.
    private const int SoftwareAdapterFlag = 2;

    // The software renderer Windows lists after the real cards.
    private const uint MicrosoftVendor = 0x1414;
    private const uint BasicRenderDevice = 0x8C;

    private static Listing Enumerate()
    {
        var adapters = new List<GpuAdapter>();
        int? warpIndex = null;
        var factory = IntPtr.Zero;
        try
        {
            if (CreateFactory(out factory) < 0 || factory == IntPtr.Zero)
                return new Listing(adapters, null);

            // Pass 6.0B2: EnumAdapters1 / GetDesc1 (flags, shared memory), one entry per LUID (a card listed twice is one card).
            var enumerate = Method<EnumAdaptersDelegate>(factory, Compositor.Native.IDXGIFactory1Slot.EnumAdapters1);
            for (uint index = 0; index < 16 && enumerate(factory, index, out var adapter) >= 0 && adapter != IntPtr.Zero; index++)
            {
                var description = Marshal.AllocHGlobal(DescriptionSize);
                try
                {
                    if (Method<GetDescDelegate>(adapter, Compositor.Native.IDXGIAdapter1Slot.GetDesc1)(adapter, description) < 0)
                        continue;

                    var (vendor, device) = ((uint)Marshal.ReadInt32(description, DescriptionBytes), (uint)Marshal.ReadInt32(description, DescriptionBytes + 4));
                    if (vendor == MicrosoftVendor && device == BasicRenderDevice)
                    {
                        warpIndex = (int)index;
                        continue;
                    }

                    var luid = IntPtr.Size == 8 ? Marshal.ReadInt64(description, LuidOffset) : 0;
                    if ((Marshal.ReadInt32(description, LuidOffset + 8) & SoftwareAdapterFlag) != 0 || (luid != 0 && adapters.Any(a => a.Luid == luid)))
                        continue;
                    var dedicated = (long)((ulong)Marshal.ReadIntPtr(description, DedicatedVideoMemoryOffset) / (1024 * 1024));
                    var shared = (long)((ulong)Marshal.ReadIntPtr(description, DedicatedVideoMemoryOffset + 2 * IntPtr.Size) / (1024 * 1024));

                    var name = (Marshal.PtrToStringUni(description, DescriptionBytes / 2) ?? "").TrimEnd('\0');
                    var end = name.IndexOf('\0');
                    var driver = Method<CheckInterfaceSupportDelegate>(adapter, Compositor.Native.IDXGIAdapterSlot.CheckInterfaceSupport)(adapter, DxgiDevice, out var version) >= 0
                        ? string.Create(CultureInfo.InvariantCulture, $"{(version >> 48) & 0xFFFF}.{(version >> 32) & 0xFFFF}.{(version >> 16) & 0xFFFF}.{version & 0xFFFF}")
                        : "";
                    adapters.Add(new GpuAdapter((int)index, (end >= 0 ? name[..end] : name).Trim())
                    {
                        VendorId = vendor,
                        DeviceId = device,
                        DriverVersion = driver,
                        DedicatedVideoMemoryMb = dedicated,
                        SharedSystemMemoryMb = shared,
                        Luid = luid,
                        Integrated = luid == 0 ? null : Compositor.Native.DxCore.IsIntegratedCard(luid)
                                     ?? Compositor.MemoryTier.IsUnifiedMemory(null, dedicated << 20, shared << 20),
                    });
                }
                finally
                {
                    Marshal.FreeHGlobal(description);
                    Marshal.Release(adapter);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or COMException or AccessViolationException or MarshalDirectiveException)
        {
            // No DXGI to ask: the choice of card is simply not offered.
        }
        finally
        {
            if (factory != IntPtr.Zero)
                Marshal.Release(factory);
        }

        return new Listing(adapters, warpIndex);
    }

    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));
}
