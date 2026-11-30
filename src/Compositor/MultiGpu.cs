using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0B2 Wave 0 spine: the opt-in N-GPU pool, who owns each offloaded workload, the cross-adapter frame handoff and its words -----
//
// User decisions (Pass 6.0B2): one master toggle plus per-workload overrides; a card that cannot share planar NV12 as a cross-adapter
// texture hands frames over through a shared row-major buffer copy; AI goes to a second GPU only when it is discrete, unless the
// integrated / unified-memory option is on. Section 8 stands: with every toggle at its default (Off) each workload stays on the Compositor
// GPU, one fault domain, exactly as before this pass. The pool never assumes DXGI index 0 is the main card.

/// <summary>Where an adapter ranks in the N-GPU pool (<see cref="GpuPool.Rank(IReadOnlyList{GpuPoolCandidate}, int, long)"/>).</summary>
internal enum GpuTier
{
    None = 0,

    /// <summary>Tier 1: the Compositor GPU (compositor, present, Track 1 decode).</summary>
    Primary = 1,

    /// <summary>Tier 2: another discrete card (e.g. a 4 GB Intel Arc A310): Track 2+ decode, strips, AI, QSV, when opted in.</summary>
    SecondaryMedia = 2,

    /// <summary>Tier 3: an integrated / unified-memory GPU, used only when opted in with ample free system memory.</summary>
    Integrated = 3,
}

/// <summary>
/// What ranking needs to know about one adapter: GpuAdapters' DXGI listing plus DXCore's IsIntegrated (null when unknown) and DXGI's
/// shared system memory (0 when unknown).
/// </summary>
internal readonly record struct GpuPoolCandidate(int Index, long Luid, uint VendorId, uint DeviceId, long DedicatedBytes, long SharedBytes, bool? Integrated, string Name)
{
    /// <summary>The Microsoft Basic Render Driver (WARP): never pooled.</summary>
    public const uint MicrosoftVendor = 0x1414;

    /// <summary>Dedicated memory below which an adapter of unknown kind reads as integrated (a carve-out, not a card's own VRAM).</summary>
    public const long SmallestDiscreteBytes = 512L << 20;

    public bool IsSoftware => VendorId == MicrosoftVendor;

    /// <summary>Integrated / unified memory: DXCore's answer when known, else a small carve-out or MemoryTier's DXGI size heuristic.</summary>
    public bool Unified => Integrated ?? (DedicatedBytes < SmallestDiscreteBytes || MemoryTier.IsUnifiedMemory(null, DedicatedBytes, SharedBytes));

    public static GpuPoolCandidate Of(GpuAdapter adapter, long sharedBytes = 0, bool? integrated = null) =>
        new(adapter.Index, adapter.Luid, adapter.VendorId, adapter.DeviceId, adapter.DedicatedVideoMemoryMb << 20, sharedBytes, integrated, adapter.Name);
}

internal readonly record struct GpuPoolMember(GpuPoolCandidate Adapter, GpuTier Tier);

/// <summary>The ranked pool: the Primary first, then Tier 2 cards (most VRAM first), then Tier 3 (most shared memory first).</summary>
internal sealed record GpuPoolRanking(IReadOnlyList<GpuPoolMember> Members)
{
    public static GpuPoolRanking Empty { get; } = new([]);

    public GpuPoolMember? Primary => First(GpuTier.Primary);

    public GpuPoolMember? Secondary => First(GpuTier.SecondaryMedia);

    public GpuPoolMember? Integrated => First(GpuTier.Integrated);

    /// <summary>One adapter (or none): every workload is the Compositor GPU's whatever the settings say.</summary>
    public bool IsSingleGpu => Members.Count <= 1;

    public IEnumerable<GpuPoolMember> OfTier(GpuTier tier) => Members.Where(m => m.Tier == tier);

    public GpuPoolMember? ByIndex(int index)
    {
        foreach (var member in Members)
        {
            if (member.Adapter.Index == index)
                return member;
        }

        return null;
    }

    private GpuPoolMember? First(GpuTier tier)
    {
        foreach (var member in Members)
        {
            if (member.Tier == tier)
                return member;
        }

        return null;
    }
}

internal static class GpuPool
{
    /// <summary>Free system memory Tier 3 needs before it takes any work (an iGPU's frames and models live in system RAM).</summary>
    public const long IntegratedMinimumFreeBytes = 16L << 30;

    /// <summary>
    /// Ranks the adapters (WARP excluded). Primary: the compositor's adapter by LUID, else by DXGI index, else the discrete card with the
    /// most dedicated VRAM (lowest index on a tie), else the first integrated one; never simply index 0. Every other discrete card is
    /// Tier 2, every other integrated / unified-memory one Tier 3. Pure.
    /// </summary>
    public static GpuPoolRanking Rank(IReadOnlyList<GpuPoolCandidate> candidates, int compositorIndex, long compositorLuid)
    {
        var usable = candidates.Where(c => !c.IsSoftware).ToList();
        if (usable.Count == 0)
            return GpuPoolRanking.Empty;
        var at = compositorLuid != 0 ? usable.FindIndex(c => c.Luid == compositorLuid) : -1;
        if (at < 0 && compositorIndex >= 0)
            at = usable.FindIndex(c => c.Index == compositorIndex);
        if (at < 0)
            at = usable.IndexOf(usable.OrderBy(c => c.Unified ? 1 : 0).ThenByDescending(c => c.DedicatedBytes).ThenBy(c => c.Index).First());

        var primary = usable[at];
        usable.RemoveAt(at);
        List<GpuPoolMember> members = [new(primary, GpuTier.Primary)];
        members.AddRange(usable.Where(c => !c.Unified).OrderByDescending(c => c.DedicatedBytes).ThenBy(c => c.Index).Select(c => new GpuPoolMember(c, GpuTier.SecondaryMedia)));
        members.AddRange(usable.Where(c => c.Unified).OrderByDescending(c => c.SharedBytes).ThenBy(c => c.Index).Select(c => new GpuPoolMember(c, GpuTier.Integrated)));
        return new(members);
    }

    /// <summary>The DXGI listing ranked (shared memory and IsIntegrated unknown: the dedicated-size heuristic decides Tier 3).</summary>
    public static GpuPoolRanking Rank(IReadOnlyList<GpuAdapter> adapters, int compositorIndex, long compositorLuid) =>
        Rank(adapters.Select(a => GpuPoolCandidate.Of(a)).ToList(), compositorIndex, compositorLuid);

    /// <summary>Tier 3 may take work: opted in (AppSettings.MultiGpuIntegratedOverflow) and at least 16 GB of system memory free. Pure.</summary>
    public static bool IntegratedEligible(bool optedIn, long freeSystemBytes) => optedIn && freeSystemBytes >= IntegratedMinimumFreeBytes;
}

// ----- Workloads and their owners -----

/// <summary>The work a second (or third) GPU may take, each behind the master toggle and its own override.</summary>
internal enum GpuWorkload
{
    /// <summary>(a) Video Track 2+ decode in an isolated worker, NV12 handed across to the primary FrameCache.</summary>
    TrackDecode = 0,

    /// <summary>(b) GpuProgramStrip, the Sequence Overview Scrubber and hover previews.</summary>
    Strips = 1,

    /// <summary>(c) HandPeg.AiWorker.exe jobs (AiRouting decides per job).</summary>
    Ai = 2,

    /// <summary>(d) The Live Encoded Preview and export fed across to the export encoder's card (e.g. QSV on an Arc).</summary>
    EncodedPreview = 3,
}

/// <summary>The Multi-GPU settings as one snapshot (AppSettings.MultiGpu.cs).</summary>
internal readonly record struct MultiGpuChoice(bool Master, string TrackDecode, string Strips, string Ai, string EncodedPreview, bool IntegratedOverflow,
    int SecondaryAdapter, int DecodeLanes)
{
    /// <summary>Every default: master off, every override following it, no iGPU, Auto secondary, Auto decode lanes.</summary>
    public static MultiGpuChoice Defaults { get; } = new(false, AppSettings.MultiGpuFollow, AppSettings.MultiGpuFollow, AppSettings.MultiGpuFollow,
        AppSettings.MultiGpuFollow, false, HardwareRoles.Auto, 0);

    public static MultiGpuChoice From(AppSettings settings) => new(settings.MultiGpuEnabled, settings.MultiGpuTrackDecode, settings.MultiGpuStrips,
        settings.MultiGpuAi, settings.MultiGpuEncodedPreview, settings.MultiGpuIntegratedOverflow, settings.MultiGpuSecondaryAdapter, settings.MultiGpuDecodeLanes);

    public string Override(GpuWorkload workload) => workload switch
    {
        GpuWorkload.TrackDecode => TrackDecode,
        GpuWorkload.Strips => Strips,
        GpuWorkload.Ai => Ai,
        GpuWorkload.EncodedPreview => EncodedPreview,
        _ => AppSettings.MultiGpuOff,
    };
}

/// <summary>Why a workload stayed on (or came back to) the Compositor GPU; the diagnostics readout names it.</summary>
internal enum MultiGpuFallback
{
    None = 0,
    Off = 1,
    WorkloadOff = 2,
    NoSecondary = 3,
    Faulted = 4,
    IntegratedNotAllowed = 5,
    LowSystemMemory = 6,
    EncoderOnPrimary = 7,
    NoEncoderCard = 8,

    /// <summary>F19: the AI worker declined its last job: no GPU had room for the model then.</summary>
    NoRoom = 9,
}

/// <summary>The adapter that owns a workload (DXGI index, LUID, tier), whether that is off the Compositor GPU, and why.</summary>
internal readonly record struct GpuWorkloadOwner(GpuWorkload Workload, int AdapterIndex, long Luid, GpuTier Tier, bool Offloaded, MultiGpuFallback Fallback, string Why);

internal static class MultiGpuPolicy
{
    /// <summary>The Decode Lanes Override choices: 0 Auto (VideoDecodePolicy's table), else 1, 2 or 3 queues.</summary>
    public static IReadOnlyList<int> DecodeLaneChoices { get; } = [0, 1, 2, 3];

    /// <summary>A workload's override wins either way ("on" opts it in with the master off, "off" keeps it home); "auto" follows the master.</summary>
    public static bool WorkloadOn(GpuWorkload workload, in MultiGpuChoice choice) => choice.Override(workload) switch
    {
        AppSettings.MultiGpuOn => true,
        AppSettings.MultiGpuOff => false,
        _ => choice.Master,
    };

    /// <summary>
    /// The owner of <paramref name="workload"/>. Off (the default) or a single GPU: the Compositor GPU. On: the chosen secondary, else the
    /// first unfaulted Tier 2 card, else Tier 3 when opted in with <see cref="GpuPool.IntegratedMinimumFreeBytes"/> free, else the Compositor
    /// GPU saying why. The Encoded Preview goes to the card of the export encoder's vendor (<paramref name="encoderVendor"/>, Section 8),
    /// fed across the adapters instead of through system memory (a Tier 3 card only when eligible, as above). Pure but for <see cref="MultiGpuFaults"/>.
    /// </summary>
    public static GpuWorkloadOwner Resolve(GpuWorkload workload, in MultiGpuChoice choice, GpuPoolRanking pool, long freeSystemBytes, uint encoderVendor = 0)
    {
        if (!WorkloadOn(workload, choice))
            return Home(workload, pool, choice.Override(workload) == AppSettings.MultiGpuOff ? MultiGpuFallback.WorkloadOff : MultiGpuFallback.Off);
        var integrated = GpuPool.IntegratedEligible(choice.IntegratedOverflow, freeSystemBytes);
        if (workload == GpuWorkload.EncodedPreview)
            return EncoderOwner(pool, encoderVendor, choice.IntegratedOverflow, integrated);

        if (choice.SecondaryAdapter >= 0 && pool.ByIndex(choice.SecondaryAdapter) is { Tier: not GpuTier.Primary } chosen && !MultiGpuFaults.IsFaulted(chosen.Adapter.Luid, workload)
            && (chosen.Tier == GpuTier.SecondaryMedia || integrated))
            return Away(workload, chosen, "As chosen");

        var faulted = false;
        foreach (var card in pool.OfTier(GpuTier.SecondaryMedia))
        {
            if (!MultiGpuFaults.IsFaulted(card.Adapter.Luid, workload))
                return Away(workload, card, "Second GPU");
            faulted = true;
        }

        if (pool.Integrated is not null)
        {
            if (!choice.IntegratedOverflow)
                return Home(workload, pool, faulted ? MultiGpuFallback.Faulted : MultiGpuFallback.IntegratedNotAllowed);
            if (!integrated)
                return Home(workload, pool, MultiGpuFallback.LowSystemMemory);
            foreach (var igpu in pool.OfTier(GpuTier.Integrated))
            {
                if (!MultiGpuFaults.IsFaulted(igpu.Adapter.Luid, workload))
                    return Away(workload, igpu, "Integrated GPU");
                faulted = true;
            }
        }

        return Home(workload, pool, faulted ? MultiGpuFallback.Faulted : MultiGpuFallback.NoSecondary);
    }

    /// <summary>
    /// VideoDecode queues for the advanced Decode Lanes Override (0 Auto, 1-3): a sticky fault step-down and AMD VCN (one serialized queue,
    /// BugCheck 0x119) are always 1; an override otherwise replaces VideoDecodePolicy's table, capped at MaxDecodeQueues. Pure but for the latch.
    /// </summary>
    public static int DecodeQueues(int lanesOverride, uint vendorId, uint deviceId, long adapterLuid)
    {
        if (VideoDecodePolicy.IsSteppedDown(adapterLuid) || VideoDecodePolicy.SingleDecodeQueue(vendorId))
            return 1;
        return lanesOverride is >= 1 and <= VideoDecodePolicy.MaxDecodeQueues ? lanesOverride : VideoDecodePolicy.EffectiveDecodeQueues(vendorId, deviceId, adapterLuid);
    }

    // The encoder vendor's card fed across the adapters; a Tier 3 card only when eligible (opted in, 16 GB free). Otherwise home: the
    // chosen encoder keeps Section 8's system-memory NV12 feed on its own LUID, and the fallback says why.
    private static GpuWorkloadOwner EncoderOwner(GpuPoolRanking pool, uint encoderVendor, bool integratedOptedIn, bool integratedEligible)
    {
        if (encoderVendor == 0 || pool.Primary is { } primary && primary.Adapter.VendorId == encoderVendor)
            return Home(GpuWorkload.EncodedPreview, pool, MultiGpuFallback.EncoderOnPrimary);
        var faulted = false;
        MultiGpuFallback? ineligible = null;
        foreach (var card in pool.Members)
        {
            if (card.Tier == GpuTier.Primary || card.Adapter.VendorId != encoderVendor)
                continue;
            if (MultiGpuFaults.IsFaulted(card.Adapter.Luid, GpuWorkload.EncodedPreview))
            {
                faulted = true;
                continue;
            }

            if (card.Tier == GpuTier.Integrated && !integratedEligible)
            {
                ineligible ??= integratedOptedIn ? MultiGpuFallback.LowSystemMemory : MultiGpuFallback.IntegratedNotAllowed;
                continue;
            }

            return Away(GpuWorkload.EncodedPreview, card, "Encoder's GPU");
        }

        return Home(GpuWorkload.EncodedPreview, pool, faulted ? MultiGpuFallback.Faulted : ineligible ?? MultiGpuFallback.NoEncoderCard);
    }

    private static GpuWorkloadOwner Away(GpuWorkload workload, GpuPoolMember card, string why) =>
        new(workload, card.Adapter.Index, card.Adapter.Luid, card.Tier, true, MultiGpuFallback.None, why);

    private static GpuWorkloadOwner Home(GpuWorkload workload, GpuPoolRanking pool, MultiGpuFallback fallback) => pool.Primary is { } primary
        ? new(workload, primary.Adapter.Index, primary.Adapter.Luid, GpuTier.Primary, false, fallback, MultiGpuDiagnostics.Reason(fallback))
        : new(workload, HardwareRoles.Auto, 0, GpuTier.Primary, false, fallback, MultiGpuDiagnostics.Reason(fallback));
}

/// <summary>
/// Sticky per-LUID (whole-adapter TDR/hang/crash) and per-(LUID, workload) fault latch for offload adapters: a whole-adapter fault moves
/// every workload back to the Compositor GPU for the session, while a workload-scoped refusal (e.g. Track 2+ cross-adapter heap refusal
/// <c>0x80070057</c> on Intel Arc A310) latches only that workload so unrelated workloads like <see cref="GpuWorkload.Strips"/> keep using the card.
/// </summary>
internal static class MultiGpuFaults
{
    private static readonly ConcurrentDictionary<long, string> Latched = new();
    private static readonly ConcurrentDictionary<(long Luid, GpuWorkload Workload), string> ScopedLatched = new();

    public static bool IsFaulted(long adapterLuid) => adapterLuid != 0 && Latched.ContainsKey(adapterLuid);

    public static bool IsFaulted(long adapterLuid, GpuWorkload workload) =>
        adapterLuid != 0 && (Latched.ContainsKey(adapterLuid) || ScopedLatched.ContainsKey((adapterLuid, workload)));

    public static string Reason(long adapterLuid) => Latched.TryGetValue(adapterLuid, out var why) ? why : "";

    public static string Reason(long adapterLuid, GpuWorkload workload) =>
        Latched.TryGetValue(adapterLuid, out var why) ? why
        : ScopedLatched.TryGetValue((adapterLuid, workload), out var scoped) ? scoped
        : "";

    /// <summary>Latches <paramref name="adapterLuid"/> for all workloads (device loss, TDR, crash, hang); true the first time.</summary>
    public static bool Latch(long adapterLuid, string reason)
    {
        if (adapterLuid == 0 || !Latched.TryAdd(adapterLuid, reason))
            return false;
        GpuNativeBreadcrumbs.Mark("MultiGpu", string.Create(CultureInfo.InvariantCulture, $"offload adapter LUID 0x{adapterLuid:X} latched off: {reason}"));
        return true;
    }

    /// <summary>Latches <paramref name="adapterLuid"/> for <paramref name="workload"/> only (e.g. TrackDecode cross-adapter heap refusal); true the first time.</summary>
    public static bool Latch(long adapterLuid, GpuWorkload workload, string reason)
    {
        if (adapterLuid == 0 || !ScopedLatched.TryAdd((adapterLuid, workload), reason))
            return false;
        GpuNativeBreadcrumbs.Mark("MultiGpu", string.Create(CultureInfo.InvariantCulture, $"offload adapter LUID 0x{adapterLuid:X} latched off for {workload}: {reason}"));
        return true;
    }

    /// <summary>True when <paramref name="reason"/> describes a cross-adapter heap/buffer refusal (scoped to TrackDecode, not a whole-card TDR).</summary>
    internal static bool IsCrossAdapterRefusal(string reason) =>
        reason.Contains("cross-adapter", StringComparison.OrdinalIgnoreCase)
        || reason.Contains("CreateHeap", StringComparison.OrdinalIgnoreCase)
        || reason.Contains("80070057", StringComparison.OrdinalIgnoreCase)
        || reason.Contains("cannot open", StringComparison.OrdinalIgnoreCase)
        || reason.Contains("cannot be placed", StringComparison.OrdinalIgnoreCase);

    /// <summary>Test seam: clears both whole-LUID and workload-scoped latches between golden cases.</summary>
    internal static void ResetForTests()
    {
        Latched.Clear();
        ScopedLatched.Clear();
    }
}

/// <summary>The live diagnostics readout (Settings > Export &amp; Hardware > Multi-GPU): which adapter owns each workload, and why.</summary>
internal static class MultiGpuDiagnostics
{
    public static IReadOnlyList<GpuWorkload> Workloads { get; } = [GpuWorkload.TrackDecode, GpuWorkload.Strips, GpuWorkload.Ai, GpuWorkload.EncodedPreview];

    /// <summary>The workload's label (Concise UI Microcopy Law: at most 4 words).</summary>
    public static string Label(GpuWorkload workload) => workload switch
    {
        GpuWorkload.TrackDecode => "Track 2+ Decode",
        GpuWorkload.Strips => "Strips & Scrubber",
        GpuWorkload.Ai => "AI Worker",
        GpuWorkload.EncodedPreview => "Encoded Preview",
        _ => "",
    };

    public static string Reason(MultiGpuFallback fallback) => fallback switch
    {
        MultiGpuFallback.Off => "Multi-GPU off",
        MultiGpuFallback.WorkloadOff => "Off for this workload",
        MultiGpuFallback.NoSecondary => "No second GPU",
        MultiGpuFallback.Faulted => "Second GPU faulted",
        MultiGpuFallback.IntegratedNotAllowed => "Integrated GPU not allowed",
        MultiGpuFallback.LowSystemMemory => "Needs 16 GB free memory",
        MultiGpuFallback.EncoderOnPrimary => "Encoder on Compositor GPU",
        MultiGpuFallback.NoEncoderCard => "No encoder GPU",
        MultiGpuFallback.NoRoom => "No GPU has room",
        _ => "",
    };

    /// <summary>"Track 2+ Decode: 2: Intel(R) Arc(TM) A310 (Second GPU)", or "...: Compositor GPU (Multi-GPU off)".</summary>
    public static string Line(in GpuWorkloadOwner owner, GpuPoolRanking pool)
    {
        var card = owner.Offloaded && pool.ByIndex(owner.AdapterIndex) is { } member
            ? string.Create(CultureInfo.InvariantCulture, $"{member.Adapter.Index}: {member.Adapter.Name}")
            : "Compositor GPU";
        return owner.Why.Length > 0 ? $"{Label(owner.Workload)}: {card} ({owner.Why})" : $"{Label(owner.Workload)}: {card}";
    }

    /// <summary>
    /// One line per workload, in <see cref="Workloads"/> order. F19: <paramref name="liveAi"/> (AiWorkerHost.LiveAiOwner: the running worker's
    /// card, or the job it last declined) replaces the policy's preference for the AI Worker line, since per-job routing decides it.
    /// </summary>
    public static IReadOnlyList<string> Lines(in MultiGpuChoice choice, GpuPoolRanking pool, long freeSystemBytes, uint encoderVendor, GpuWorkloadOwner? liveAi = null)
    {
        var lines = new List<string>(Workloads.Count);
        foreach (var workload in Workloads)
            lines.Add(Line(workload == GpuWorkload.Ai && liveAi is { } live ? live : MultiGpuPolicy.Resolve(workload, choice, pool, freeSystemBytes, encoderVendor), pool));
        return lines;
    }
}

// ----- Cross-adapter NV12 handoff (secondary decode worker -> primary FrameCache) -----

/// <summary>How a secondary worker's decoded NV12 reaches the primary: a shared cross-adapter texture, or a shared row-major buffer copy.</summary>
internal enum CrossAdapterMode
{
    None = 0,

    /// <summary>D3D12_HEAP_FLAG_SHARED_CROSS_ADAPTER planar NV12 texture in D3D12_TEXTURE_LAYOUT_ROW_MAJOR (both devices support it).</summary>
    SharedTexture = 1,

    /// <summary>The fallback (user decision): the secondary copies both planes into a shared cross-adapter buffer the primary copies out of.</summary>
    SharedBuffer = 2,
}

/// <summary>A shared buffer's NV12 layout: luma rows at 0, chroma rows at <see cref="ChromaOffset"/>, both at the pitch alignment.</summary>
internal readonly record struct CrossAdapterFootprint(int Width, int Height, int LumaPitch, long ChromaOffset, int ChromaPitch, long TotalBytes);

internal static class CrossAdapterContract
{
    /// <summary>D3D12_HEAP_FLAG_SHARED | D3D12_HEAP_FLAG_SHARED_CROSS_ADAPTER.</summary>
    public const uint HeapFlags = 0x1 | 0x20;

    /// <summary>D3D12_RESOURCE_FLAG_ALLOW_CROSS_ADAPTER.</summary>
    public const uint ResourceFlags = 0x10;

    /// <summary>D3D12_FENCE_FLAG_SHARED | D3D12_FENCE_FLAG_SHARED_CROSS_ADAPTER (one fence per lane, signalled after each slot's copy).</summary>
    public const uint FenceFlags = 0x1 | 0x2;

    /// <summary>D3D12_TEXTURE_LAYOUT_ROW_MAJOR, which a cross-adapter texture requires.</summary>
    public const int RowMajorLayout = 1;

    /// <summary>D3D12_TEXTURE_DATA_PITCH_ALIGNMENT, D3D12_TEXTURE_DATA_PLACEMENT_ALIGNMENT and the heap size granularity (64 KB).</summary>
    public const int PitchAlignment = 256, PlacementAlignment = 512, HeapAlignment = 64 * 1024;

    /// <summary>
    /// Slots per lane (decode-ahead without stalling either queue; Pass 6.0.3: twelve, the frames packed at their own size into one shared
    /// arena per lane), and cross-adapter decode lanes (one producer worker each, CrossAdapterRing).
    /// </summary>
    public const int Slots = 12, MaxLanes = 3;

    /// <summary>GpuNativeBreadcrumbs op names around each cross-adapter native call (heap, open, fence, copy, wait).</summary>
    public const string CrumbHeap = "CrossAdapterHeap", CrumbOpenHeap = "CrossAdapterOpenHeap", CrumbFence = "CrossAdapterFence",
        CrumbOpenFence = "CrossAdapterOpenFence", CrumbCopy = "CrossAdapterCopy", CrumbWait = "CrossAdapterWait";

    public static IReadOnlyList<string> Crumbs { get; } = [CrumbHeap, CrumbOpenHeap, CrumbFence, CrumbOpenFence, CrumbCopy, CrumbWait];

    /// <summary>
    /// The handoff both devices can do: a shared planar NV12 texture only when both report CrossAdapterRowMajorTextureSupported and the
    /// row-major NV12 texture was made; else the shared buffer copy. Pure.
    /// </summary>
    public static CrossAdapterMode Choose(bool rowMajorTextureSupported, bool planarRowMajorMade) =>
        rowMajorTextureSupported && planarRowMajorMade ? CrossAdapterMode.SharedTexture : CrossAdapterMode.SharedBuffer;

    /// <summary>The shared buffer layout of a <paramref name="width"/> x <paramref name="height"/> NV12 frame (even sizes, at least 2). Pure.</summary>
    public static CrossAdapterFootprint Nv12(int width, int height)
    {
        var w = Math.Max(2, (Math.Max(width, 1) + 1) & ~1);
        var h = Math.Max(2, (Math.Max(height, 1) + 1) & ~1);
        var pitch = (int)Align(w, PitchAlignment);
        var chroma = Align((long)pitch * h, PlacementAlignment);
        return new(w, h, pitch, chroma, pitch, Align(chroma + (long)pitch * (h / 2), HeapAlignment));
    }

    /// <summary>
    /// Pass 6.0.3: a frame's packed layout in a lane's shared arena: as <see cref="Nv12"/> but its total only rounded to the placement alignment
    /// (the next frame's offset), so a downscaled tile takes its own NV12 footprint, never a UHD slot. Pure.
    /// </summary>
    public static CrossAdapterFootprint Packed(int width, int height)
    {
        var full = Nv12(width, height);
        return full with { TotalBytes = Align(full.ChromaOffset + (long)full.ChromaPitch * (full.Height / 2), PlacementAlignment) };
    }

    /// <summary>
    /// Pass 6.0.3: where a <paramref name="bytes"/> frame goes in a lane's <paramref name="arenaBytes"/> arena after <paramref name="head"/>
    /// (the end of the last one), wrapping to 0, clear of every region in <paramref name="busy"/> (frames the consumer has not acknowledged);
    /// -1 when none fits now. Pure.
    /// </summary>
    public static long Place(long head, long bytes, long arenaBytes, ReadOnlySpan<(long Offset, long Bytes)> busy)
    {
        if (bytes <= 0 || bytes > arenaBytes)
            return -1;
        foreach (var start in (ReadOnlySpan<long>)[Align(Math.Max(head, 0), PlacementAlignment), 0])
        {
            if (start + bytes > arenaBytes)
                continue;
            var clear = true;
            foreach (var (offset, length) in busy)
                clear &= length <= 0 || start + bytes <= offset || offset + length <= start;
            if (clear)
                return start;
        }

        return -1;
    }

    /// <summary>NT names of lane <paramref name="lane"/>'s shared heap (Pass 6.0.3: one arena, slot 0) and fence, and of the slot ring section.</summary>
    public static string HeapName(string baseName, int lane, int slot) => string.Create(CultureInfo.InvariantCulture, $"{baseName}.xa{lane}.{slot}");

    public static string FenceName(string baseName, int lane) => string.Create(CultureInfo.InvariantCulture, $"{baseName}.xaf{lane}");

    public static string RingName(string baseName) => baseName + ".xar";

    private static long Align(long value, long alignment) => (value + alignment - 1) / alignment * alignment;
}

/// <summary>
/// One handoff slot in the ring section (<see cref="CrossAdapterContract.RingName"/>), single producer (the secondary worker) and single
/// consumer (the primary). A seqlock: <see cref="Sequence"/> is odd while written and even (non-zero) once whole, and the consumer adopts it
/// only when the frame number it expects is the one the slot holds (the F37 lesson: a skipped frame never reads stale slot contents).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = Bytes)]
internal struct CrossAdapterSlot
{
    public const int Bytes = 64;

    [FieldOffset(0)] public long Sequence;
    [FieldOffset(8)] public long FrameNumber;
    [FieldOffset(16)] public long SourcePathHash;
    [FieldOffset(24)] public ulong FenceValue;
    [FieldOffset(32)] public double MediaSeconds;
    [FieldOffset(40)] public int SourceId;
    [FieldOffset(44)] public int Mode;
    [FieldOffset(48)] public int Width;
    [FieldOffset(52)] public int Height;
    [FieldOffset(56)] public int LumaPitch;

    /// <summary>The consumer's acknowledgement: the sequence it adopted (the producer reuses a slot only once it is acknowledged).</summary>
    [FieldOffset(60)] public int Acknowledged;
}

internal static class CrossAdapterSlots
{
    /// <summary>Producer: writes the slot's frame (odd sequence first, the even one last) once its copy's fence value is known.</summary>
    public static void Publish(ref CrossAdapterSlot slot, long frameNumber, int sourceId, long pathHash, double mediaSeconds, CrossAdapterMode mode,
        int width, int height, int lumaPitch, ulong fenceValue)
    {
        var next = (Volatile.Read(ref slot.Sequence) | 1) + 1;
        // Full barrier (not a release-only store): no payload store below may become visible before the odd marker (ARM64 stlr).
        _ = Interlocked.Exchange(ref slot.Sequence, next - 1);
        (slot.FrameNumber, slot.SourceId, slot.SourcePathHash, slot.MediaSeconds) = (frameNumber, sourceId, pathHash, mediaSeconds);
        (slot.Mode, slot.Width, slot.Height, slot.LumaPitch, slot.FenceValue) = ((int)mode, width, height, lumaPitch, fenceValue);
        Volatile.Write(ref slot.Sequence, next);
    }

    /// <summary>
    /// Consumer: true when the slot is whole (even, non-zero sequence, unchanged across the read) and holds <paramref name="expectedFrame"/>
    /// of the source <paramref name="sourceId"/> with path hash <paramref name="pathHash"/> (a reused source id never admits another clip's
    /// pixels); the copy is in <paramref name="frame"/>. A stale or torn slot is neither read nor acknowledged.
    /// </summary>
    public static bool TryRead(ref CrossAdapterSlot slot, long expectedFrame, int sourceId, long pathHash, out CrossAdapterSlot frame)
    {
        frame = default;
        var before = Volatile.Read(ref slot.Sequence);
        if (before == 0 || (before & 1) != 0)
            return false;
        frame = slot;
        Interlocked.MemoryBarrier();
        return Volatile.Read(ref slot.Sequence) == before && frame.FrameNumber == expectedFrame && frame.SourceId == sourceId && frame.SourcePathHash == pathHash;
    }

    /// <summary>
    /// Consumer: retires a superseded slot without adopting it (a seek made its frame obsolete), so a lane whose every slot holds such
    /// frames never exhausts. A lane carries one source stream at a time: the slot is superseded when it holds another source (id or path
    /// hash) or a frame outside [<paramref name="wantedFrom"/>, <paramref name="wantedTo"/>]. Retired only when whole (a stable even,
    /// non-zero sequence), not yet acknowledged, and its copy has completed (its FenceValue at or below the shared fence's
    /// <paramref name="completedFence"/>), so a shared heap still being copied is never handed back. True when retired.
    /// </summary>
    public static bool Discard(ref CrossAdapterSlot slot, int sourceId, long pathHash, long wantedFrom, long wantedTo, ulong completedFence)
    {
        var before = Volatile.Read(ref slot.Sequence);
        if (before == 0 || (before & 1) != 0 || Volatile.Read(ref slot.Acknowledged) == unchecked((int)before))
            return false;
        var frame = slot;
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref slot.Sequence) != before || frame.FenceValue > completedFence)
            return false;
        var wanted = frame.SourceId == sourceId && frame.SourcePathHash == pathHash && frame.FrameNumber >= wantedFrom && frame.FrameNumber <= wantedTo;
        if (wanted)
            return false;
        Acknowledge(ref slot, before);
        return true;
    }

    /// <summary>Consumer: acknowledges the adopted sequence (low 32 bits), releasing the slot to the producer.</summary>
    public static void Acknowledge(ref CrossAdapterSlot slot, long sequence) => Volatile.Write(ref slot.Acknowledged, unchecked((int)sequence));

    /// <summary>Producer: the slot may be overwritten (never written, or its last sequence acknowledged).</summary>
    public static bool Free(ref CrossAdapterSlot slot)
    {
        var sequence = Volatile.Read(ref slot.Sequence);
        return sequence == 0 || Volatile.Read(ref slot.Acknowledged) == unchecked((int)sequence);
    }
}

// ----- Control words (the free control-block space after NextGenControl's, before ScopesRequested) -----

/// <summary>Bits of <see cref="MultiGpuControl.MultiGpuEnable"/> (editor): the offloads this worker may take part in. 0 (default): none.</summary>
[Flags]
internal enum MultiGpuEnableBits
{
    None = 0,

    /// <summary>Adopt Track 2+ frames a secondary worker hands across (the primary worker).</summary>
    CrossAdapterDecode = 1,

    /// <summary>
    /// The Encoded Preview offloaded to the export encoder vendor's card (F16), as resolved at the worker's start: the card itself comes with
    /// each preview configuration (<see cref="MultiGpuControl.EncoderPinLuid"/>, A1-6), and the worker publishes the LUID it consumes frames on
    /// (<see cref="MultiGpuControl.EncoderLuid"/>). Frames reach it as Section 8's system-memory NV12: an encoder MFT takes system-memory or
    /// D3D11 samples, never a D3D12 cross-adapter heap.
    /// </summary>
    CrossAdapterEncode = 2,
}

/// <summary>Bits of <see cref="MultiGpuControl.TurboDisable"/> (editor or tests): Scrub Turbo paths switched off. 0 (default): all on.</summary>
[Flags]
internal enum TurboDisableBits
{
    None = 0,
    KeyframeScrub = 1,
    OcclusionCulling = 2,
    Downscale = 4,
    ProgressivePresent = 8,
    SubmissionRing = 16,
}

/// <summary>Bits of <see cref="MultiGpuControl.TurboState"/> (worker), for the last drawn scene.</summary>
[Flags]
internal enum TurboStateBits
{
    None = 0,
    KeyframeOnly = 1,
    Progressive = 2,
    Occluded = 4,
}

/// <summary>
/// Pass 6.0B2 control words: offsets into ControlBlock's free space [<see cref="SpaceStart"/>, <see cref="SpaceEnd"/>), after
/// NextGenControl's (1712..1848) and before ScopesRequested (2044). Worker words are reset when a worker starts; editor words are not.
/// </summary>
internal static class MultiGpuControl
{
    public const int SpaceStart = 1848, SpaceEnd = 1952;

    /// <summary>long (worker): Track 2+ frames adopted from a secondary worker; the secondary's LUID (0: none bound).</summary>
    public const int CrossAdapterFrames = 1848, SecondaryLuid = 1856;

    /// <summary>long (worker): scrub frames presented on key frames only; lower-layer decodes skipped as occluded; downscaled decodes.</summary>
    public const int KeyframeScrubFrames = 1864, OccludedSkips = 1872, DownscaledDecodes = 1880;

    /// <summary>int (worker): CrossAdapterMode in use; handoffs that fell back (texture to buffer, or to local decode).</summary>
    public const int CrossAdapterModeWord = 1888, CrossAdapterFallbacks = 1892;

    /// <summary>int (editor): MultiGpuEnableBits; TurboDisableBits.</summary>
    public const int MultiGpuEnable = 1896, TurboDisable = 1900;

    /// <summary>int (worker): TurboStateBits; the adaptive snap dwell, ms; the bottom layers the last scene hid (OcclusionCulling).</summary>
    public const int TurboState = 1904, ScrubDwellMs = 1908, OccludedBelow = 1912;

    /// <summary>int (editor): the Decode Lanes Override (0 Auto, 1-3); int (worker): the VideoDecode queues in use.</summary>
    public const int DecodeLanesOverride = 1916, DecodeLanesActive = 1920;

    /// <summary>float (worker): the playhead's scrub velocity, timeline seconds per second.</summary>
    public const int ScrubVelocity = 1924;

    /// <summary>int (worker): the MultiGpuFallback of the cross-adapter path; the CompositorWorkerRole this worker runs as.</summary>
    public const int FallbackWord = 1928, WorkerRoleWord = 1932;

    /// <summary>
    /// long (worker, F16): the LUID of the card whose hardware encoder consumes the Live Encoded Preview's frames (0: none, software, or an
    /// encoder found on no particular card), so the offload is verified where the frames are encoded (ControlBlock.LoopbackFramesEncoded).
    /// </summary>
    public const int EncoderLuid = 1936;

    /// <summary>
    /// long (editor, A1-6): the card the Live Encoded Preview's encoder is pinned to, resolved by the editor for the active export encoder
    /// whenever the preview's configuration changes (GpuPreviewEngine.SetLoopback): the Encoded Preview offload's eligible, unfaulted owner of
    /// that encoder's vendor; 0 for no pin (Section 8's own search). The worker uses it as given, never looking a vendor's card up itself.
    /// </summary>
    public const int EncoderPinLuid = 1944;

    /// <summary>Every word: offset, size, name and whether the worker owns it (the overlap and reset goldens).</summary>
    public static IReadOnlyList<(int Offset, int Size, string Name, bool Worker)> Words { get; } =
    [
        (CrossAdapterFrames, 8, nameof(CrossAdapterFrames), true), (SecondaryLuid, 8, nameof(SecondaryLuid), true),
        (KeyframeScrubFrames, 8, nameof(KeyframeScrubFrames), true), (OccludedSkips, 8, nameof(OccludedSkips), true),
        (DownscaledDecodes, 8, nameof(DownscaledDecodes), true), (CrossAdapterModeWord, 4, nameof(CrossAdapterModeWord), true),
        (CrossAdapterFallbacks, 4, nameof(CrossAdapterFallbacks), true), (MultiGpuEnable, 4, nameof(MultiGpuEnable), false),
        (TurboDisable, 4, nameof(TurboDisable), false), (TurboState, 4, nameof(TurboState), true), (ScrubDwellMs, 4, nameof(ScrubDwellMs), true),
        (OccludedBelow, 4, nameof(OccludedBelow), true), (DecodeLanesOverride, 4, nameof(DecodeLanesOverride), false),
        (DecodeLanesActive, 4, nameof(DecodeLanesActive), true), (ScrubVelocity, 4, nameof(ScrubVelocity), true), (FallbackWord, 4, nameof(FallbackWord), true),
        (WorkerRoleWord, 4, nameof(WorkerRoleWord), true), (EncoderLuid, 8, nameof(EncoderLuid), true), (EncoderPinLuid, 8, nameof(EncoderPinLuid), false),
    ];

    public static ref int Int(ref ControlBlock control, int offset)
    {
        switch (offset)
        {
            case CrossAdapterModeWord: return ref control.MultiGpu.CrossAdapterModeWord;
            case CrossAdapterFallbacks: return ref control.MultiGpu.CrossAdapterFallbacks;
            case MultiGpuEnable: return ref control.MultiGpu.MultiGpuEnable;
            case TurboDisable: return ref control.MultiGpu.TurboDisable;
            case TurboState: return ref control.MultiGpu.TurboState;
            case ScrubDwellMs: return ref control.MultiGpu.ScrubDwellMs;
            case OccludedBelow: return ref control.MultiGpu.OccludedBelow;
            case DecodeLanesOverride: return ref control.MultiGpu.DecodeLanesOverride;
            case DecodeLanesActive: return ref control.MultiGpu.DecodeLanesActive;
            case ScrubVelocity: return ref Unsafe.As<float, int>(ref control.MultiGpu.ScrubVelocity);
            case FallbackWord: return ref control.MultiGpu.FallbackWord;
            case WorkerRoleWord: return ref control.MultiGpu.WorkerRoleWord;
            default: throw new ArgumentOutOfRangeException(nameof(offset), offset, "Outside the 6.0B2 int control words");
        }
    }

    public static ref long Long(ref ControlBlock control, int offset)
    {
        switch (offset)
        {
            case CrossAdapterFrames: return ref control.MultiGpu.CrossAdapterFrames;
            case SecondaryLuid: return ref control.MultiGpu.SecondaryLuid;
            case KeyframeScrubFrames: return ref control.MultiGpu.KeyframeScrubFrames;
            case OccludedSkips: return ref control.MultiGpu.OccludedSkips;
            case DownscaledDecodes: return ref control.MultiGpu.DownscaledDecodes;
            case EncoderLuid: return ref control.MultiGpu.EncoderLuid;
            case EncoderPinLuid: return ref control.MultiGpu.EncoderPinLuid;
            default: throw new ArgumentOutOfRangeException(nameof(offset), offset, "Outside the 6.0B2 long control words");
        }
    }

    public static ref float Float(ref ControlBlock control, int offset)
    {
        switch (offset)
        {
            case ScrubVelocity: return ref control.MultiGpu.ScrubVelocity;
            default: throw new ArgumentOutOfRangeException(nameof(offset), offset, "Outside the 6.0B2 float control words");
        }
    }

    public static MultiGpuEnableBits Enabled(ref ControlBlock control) => (MultiGpuEnableBits)Volatile.Read(ref control.MultiGpu.MultiGpuEnable);

    public static TurboDisableBits Disabled(ref ControlBlock control) => (TurboDisableBits)Volatile.Read(ref control.MultiGpu.TurboDisable);

    /// <summary>A starting worker's words: nothing adopted, skipped or bound (the editor's MultiGpuEnable, TurboDisable and lanes override stay).</summary>
    public static void ResetWorkerWords(ref ControlBlock control)
    {
        Volatile.Write(ref control.MultiGpu.CrossAdapterFrames, 0);
        Volatile.Write(ref control.MultiGpu.SecondaryLuid, 0);
        Volatile.Write(ref control.MultiGpu.KeyframeScrubFrames, 0);
        Volatile.Write(ref control.MultiGpu.OccludedSkips, 0);
        Volatile.Write(ref control.MultiGpu.DownscaledDecodes, 0);
        Volatile.Write(ref control.MultiGpu.CrossAdapterModeWord, 0);
        Volatile.Write(ref control.MultiGpu.CrossAdapterFallbacks, 0);
        Volatile.Write(ref control.MultiGpu.TurboState, 0);
        Volatile.Write(ref control.MultiGpu.ScrubDwellMs, 0);
        Volatile.Write(ref control.MultiGpu.OccludedBelow, 0);
        Volatile.Write(ref control.MultiGpu.DecodeLanesActive, 0);
        Volatile.Write(ref control.MultiGpu.ScrubVelocity, 0);
        Volatile.Write(ref control.MultiGpu.FallbackWord, 0);
        Volatile.Write(ref control.MultiGpu.WorkerRoleWord, 0);
        Volatile.Write(ref control.MultiGpu.EncoderLuid, 0);
    }
}
