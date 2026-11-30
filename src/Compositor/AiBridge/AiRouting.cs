namespace HandPegApp.Compositor.AiBridge;

// ----- Pass 6.0B2 Wave 0 spine: tiered AI routing across the N-GPU pool -----
//
// With Multi-GPU AI on (MultiGpuPolicy.WorkloadOn(GpuWorkload.Ai)), AiWorkerHost routes each HandPeg.AiWorker.exe job by VRAM fit,
// adapter activity and speed: a 4 GB secondary card only when QueryVideoMemoryInfo's headroom fits the model beside its active decode or
// QSV encode; background AI spills to the opt-in integrated GPU when system memory is plentiful and decode is busy; heavy and interactive
// AI goes to the Primary GPU when it is massively faster and idle. Off (the default), every job is AiPlacements.Resolve's, as in Pass 6.0B.

/// <summary>How a job is routed: whether someone waits on it, and how large it is (AiWorkerProtocol.AiJobKind says what it runs).</summary>
internal enum AiRouteClass
{
    /// <summary>The user waits on it (a Smart Lasso click, a paused RIFE frame).</summary>
    Interactive = 0,

    /// <summary>Large or long (SAM-2 encoder, export RIFE).</summary>
    Heavy = 1,

    /// <summary>No one waits (pre-segmentation, caption passes, prefetch).</summary>
    Background = 2,
}

/// <summary>
/// One adapter AI may use: its pool tier, DXGI QueryVideoMemoryInfo (local segment) budget and current usage, whether it decodes or
/// encodes now, its AI speed relative to the Primary GPU (1 = the same), and whether it is busy rendering or running another job.
/// </summary>
internal readonly record struct AiAdapterLoad(int AdapterIndex, long Luid, GpuTier Tier, long BudgetBytes, long UsageBytes, bool Decoding, bool Encoding, double Speed, bool Busy)
{
    public long Headroom => Math.Max(0, BudgetBytes - UsageBytes);
}

/// <summary>Where a job runs (DXGI index and LUID, its tier) and why, for the diagnostics readout.</summary>
internal readonly record struct AiRoute(int AdapterIndex, long Luid, GpuTier Tier, string Why);

internal static class AiRouting
{
    private const long Megabyte = 1L << 20;

    /// <summary>Kept free beside a model on every card, and in addition on a card that decodes or encodes (its DPB, bitstreams and QSV surfaces).</summary>
    public const long ModelSlackBytes = 256 * Megabyte, MediaReserveBytes = 512 * Megabyte;

    /// <summary>How much faster the Primary GPU must be than the best other card to take heavy or interactive work from it.</summary>
    public const double MassivelyFaster = 3.0;

    /// <summary>The model fits the card's headroom with its slack, plus the media reserve while it decodes or encodes. Pure.</summary>
    public static bool Fits(in AiAdapterLoad card, long modelBytes) =>
        modelBytes >= 0 && card.Headroom >= modelBytes + ModelSlackBytes + (card.Decoding || card.Encoding ? MediaReserveBytes : 0);

    /// <summary>No GPU fits the model: the host defers the job or uses its supported fallback (the processor, or the native path).</summary>
    public static AiRoute NoFit { get; } = new(-1, 0, GpuTier.None, "No GPU fits");

    /// <summary>
    /// Routes a job. Off: the Primary GPU. Primary-first when the Primary GPU is idle and fits: Heavy and Background workloads (VOD
    /// Chapterizer, SAM 2, Demucs, Whisper, RIFE) stay on Primary whenever Primary is at least as fast as the best fitting Tier 2 card;
    /// lightweight Interactive jobs stay on Primary when it is <see cref="MassivelyFaster"/> (&gt;= 3x) than the best fitting Tier 2 card
    /// (or no secondary fits). Routes to a usable Tier 2 secondary GPU (or opt-in Integrated GPU when decode is busy, for Background) when:
    /// (a) Primary is busy (playback/scrub/export), (b) Primary does not fit the model, or (c) an Interactive job has a comparably fast
    /// secondary GPU (primary.Speed &lt; MassivelyFaster * bestSpeed). Nothing fitting: <see cref="NoFit"/> (never an oversized model on
    /// the Compositor GPU). Faulted cards (MultiGpuFaults) are never chosen. Pure but for the fault latch.
    /// </summary>
    public static AiRoute Route(AiRouteClass kind, long modelBytes, in AiAdapterLoad primary, ReadOnlySpan<AiAdapterLoad> others, bool aiOffloadOn,
        bool integratedAllowed)
    {
        if (!aiOffloadOn)
            return Home(primary, "Multi-GPU AI off");

        var primaryFits = Fits(primary, modelBytes);
        var best = -1;
        var bestSpeed = 0.0;
        for (var i = 0; i < others.Length; i++)
        {
            if (others[i].Tier == GpuTier.SecondaryMedia && Usable(others[i]) && Fits(others[i], modelBytes) && others[i].Speed > bestSpeed)
                (best, bestSpeed) = (i, others[i].Speed);
        }

        // Primary-first when idle and fitting: batch/heavy workloads (VOD Chapterizer, SAM 2, Demucs, Whisper, RIFE) stay on the faster
        // Primary GPU; interactive workloads stay on Primary when MassivelyFaster (>= 3x) or no secondary GPU fits.
        if (!primary.Busy && primaryFits)
        {
            if (best < 0)
                return Home(primary, "Primary idle");
            if (primary.Speed >= MassivelyFaster * bestSpeed)
                return Home(primary, "Primary much faster");
            if (kind != AiRouteClass.Interactive && primary.Speed >= bestSpeed)
                return Home(primary, "Primary idle and faster");
        }

        if (kind != AiRouteClass.Background)
        {
            if (best < 0)
                return primaryFits ? Home(primary, "No second GPU fits") : NoFit;
            return Away(others[best], "Second GPU fits");
        }

        for (var i = 0; i < others.Length; i++)
        {
            if (others[i].Tier == GpuTier.SecondaryMedia && Usable(others[i]) && !others[i].Busy && !others[i].Decoding && !others[i].Encoding && Fits(others[i], modelBytes))
                return Away(others[i], "Second GPU idle");
        }

        var decodeBusy = primary.Decoding;
        foreach (var card in others)
            decodeBusy |= card.Decoding;
        if (integratedAllowed && decodeBusy)
        {
            foreach (var card in others)
            {
                if (card.Tier == GpuTier.Integrated && Usable(card) && Fits(card, modelBytes))
                    return Away(card, "Integrated GPU spill");
            }
        }

        return best >= 0 ? Away(others[best], "Second GPU fits") : primaryFits ? Home(primary, "No second GPU fits") : NoFit;
    }

    private static bool Usable(in AiAdapterLoad card) => !MultiGpuFaults.IsFaulted(card.Luid, GpuWorkload.Ai);

    private static AiRoute Home(in AiAdapterLoad primary, string why) => new(primary.AdapterIndex, primary.Luid, GpuTier.Primary, why);

    private static AiRoute Away(in AiAdapterLoad card, string why) => new(card.AdapterIndex, card.Luid, card.Tier, why);
}
