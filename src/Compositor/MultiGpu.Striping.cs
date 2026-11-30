using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0.3: weighted N-GPU decode striping (the Compositor GPU, Tier 2 cards and the active Tier 3 lane) -----
//
// The old split decoded Track 1 on the Compositor GPU and every track above it on one secondary. Striping deals the scene's visible videos
// out over every enabled decoder: the Compositor GPU, each unfaulted Tier 2 card and, opted in with 16 GB free, the Tier 3 iGPU as an active
// concurrent lane (CrossAdapterContract.MaxLanes lanes at most), each in proportion to its weight and sticky per clip, so a cut never moves the
// other tracks between cards. The editor writes each layer's lane into its flags (GpuLayerDescriptor.CrossAdapterLaneMask) before the scene
// is published; a lane's producer decodes only its own layers, and the primary decodes those locally only while their lane is unhealthy.

/// <summary>A cross-adapter decode lane: its index (the producer's ring lane), the pool member it runs on and its striping weight.</summary>
internal readonly record struct DecodeStripeLane(int Lane, GpuPoolMember Member, int Weight);

internal static class DecodeStriping
{
    /// <summary>The owner index of the Compositor GPU in <see cref="DecodeStripeAssigner"/>'s weights (lane n is owner n + 1).</summary>
    public const int PrimaryOwner = 0;

    /// <summary>Striping weights: a discrete card (the Compositor GPU, which also composites, or a Tier 2 card) takes two shares, an iGPU one.</summary>
    public const int DiscreteWeight = 2, IntegratedWeight = 1;

    /// <summary>The weight of a pool tier (0: none).</summary>
    public static int Weight(GpuTier tier) => tier switch
    {
        GpuTier.Primary or GpuTier.SecondaryMedia => DiscreteWeight,
        GpuTier.Integrated => IntegratedWeight,
        _ => 0,
    };

    /// <summary>
    /// The cross-adapter decode lanes the settings resolve (none unless Track 2+ decode is on): the chosen secondary first when it may take
    /// work, then every other unfaulted Tier 2 card (most VRAM first), then every unfaulted Tier 3 GPU when GpuPool.IntegratedEligible; at most
    /// <see cref="CrossAdapterContract.MaxLanes"/>, numbered in that order. Pure but for <see cref="MultiGpuFaults"/>.
    /// </summary>
    public static IReadOnlyList<DecodeStripeLane> Lanes(in MultiGpuChoice choice, GpuPoolRanking pool, long freeSystemBytes)
    {
        if (!MultiGpuPolicy.WorkloadOn(GpuWorkload.TrackDecode, choice) || pool.IsSingleGpu)
            return [];
        var integrated = GpuPool.IntegratedEligible(choice.IntegratedOverflow, freeSystemBytes);
        bool Usable(in GpuPoolMember m) => m.Tier != GpuTier.Primary && !MultiGpuFaults.IsFaulted(m.Adapter.Luid, GpuWorkload.TrackDecode) && (m.Tier == GpuTier.SecondaryMedia || integrated);
        List<GpuPoolMember> ordered = [];
        if (choice.SecondaryAdapter >= 0 && pool.ByIndex(choice.SecondaryAdapter) is { } chosen && Usable(chosen))
            ordered.Add(chosen);
        foreach (var tier in (ReadOnlySpan<GpuTier>)[GpuTier.SecondaryMedia, GpuTier.Integrated])
        {
            foreach (var member in pool.OfTier(tier))
            {
                if (Usable(member) && !ordered.Exists(m => m.Adapter.Luid == member.Adapter.Luid))
                    ordered.Add(member);
            }
        }

        var lanes = new List<DecodeStripeLane>(Math.Min(ordered.Count, CrossAdapterContract.MaxLanes));
        for (var i = 0; i < ordered.Count && lanes.Count < CrossAdapterContract.MaxLanes; i++)
            lanes.Add(new(lanes.Count, ordered[i], Weight(ordered[i].Tier)));
        return lanes;
    }

    /// <summary>The lane a layer's flags name (-1: decoded on the Compositor GPU). Pure.</summary>
    public static int LaneOf(int flags) => ((flags & GpuLayerDescriptor.CrossAdapterLaneMask) >> GpuLayerDescriptor.CrossAdapterLaneShift) - 1;

    /// <summary>The flags naming lane <paramref name="lane"/> (-1 or out of range: none). Pure.</summary>
    public static int WithLane(int flags, int lane) => (flags & ~GpuLayerDescriptor.CrossAdapterLaneMask)
        | (lane is >= 0 and < CrossAdapterContract.MaxLanes ? (lane + 1) << GpuLayerDescriptor.CrossAdapterLaneShift : 0);

    /// <summary>
    /// Each owner's share of <paramref name="units"/> stripe units by weight (largest remainder; ties to the lower owner, so the Compositor GPU
    /// first); an owner of weight 0 gets none. Pure.
    /// </summary>
    public static void Quotas(int units, ReadOnlySpan<int> weights, Span<int> quotas)
    {
        var total = 0;
        foreach (var w in weights)
            total += Math.Max(w, 0);
        quotas.Clear();
        if (total == 0 || units <= 0)
            return;
        var given = 0;
        Span<long> remainders = stackalloc long[weights.Length];
        for (var i = 0; i < weights.Length; i++)
        {
            var share = (long)units * Math.Max(weights[i], 0);
            quotas[i] = (int)(share / total);
            remainders[i] = share % total;
            given += quotas[i];
        }

        for (; given < units; given++)
        {
            var best = -1;
            for (var i = 0; i < weights.Length; i++)
            {
                if (weights[i] > 0 && (best < 0 || remainders[i] > remainders[best]))
                    best = i;
            }

            quotas[best]++;
            remainders[best] = -1;
        }
    }
}

/// <summary>
/// Sticky weighted striping of a scene's visible videos (editor side, one per player client; not thread-safe: the publishing thread only).
/// A stripe unit is a visible media layer, bottom first; a layer showing the same frame as an earlier unit (a Cutout, a blur-fill twin)
/// joins it, so one frame is never decoded on two cards. Each owner gets its weighted quota (<see cref="DecodeStriping.Quotas"/>); a unit
/// keeps the owner it had in the last scene while that owner is available and at most <see cref="StickySlack"/> over its quota (a clip
/// ending never moves the others between cards), the rest go to the owner with the most room.
/// </summary>
internal sealed class DecodeStripeAssigner
{
    /// <summary>Stripe units a scene can hold (every layer at most).</summary>
    public const int MaxUnits = 64;

    /// <summary>Units an owner may keep beyond its quota rather than move a running clip to another card.</summary>
    public const int StickySlack = 1;

    private readonly Dictionary<long, int> _owners = [];
    private readonly Dictionary<long, int> _next = [];

    /// <summary>The owner of the clip <paramref name="clipKey"/> in the last assignment (-1: none), for tests and diagnostics.</summary>
    public int OwnerOf(long clipKey) => _owners.TryGetValue(clipKey, out var owner) ? owner : -1;

    /// <summary>
    /// Writes every visible media layer's lane into its flags (<see cref="DecodeStriping.WithLane"/>) and clears it from the others.
    /// <paramref name="weights"/>: owner 0 the Compositor GPU, owner n + 1 lane n; 0 for a lane not running. Returns the units dealt to lanes.
    /// </summary>
    public int Assign(Span<GpuLayerDescriptor> layers, ReadOnlySpan<int> weights)
    {
        Span<int> unitOf = stackalloc int[layers.Length];
        Span<int> firstLayer = stackalloc int[Math.Min(layers.Length, MaxUnits)];
        var units = 0;
        for (var i = 0; i < layers.Length; i++)
        {
            ref var layer = ref layers[i];
            layer.Flags = DecodeStriping.WithLane(layer.Flags, -1);
            unitOf[i] = -1;
            if (layer.SourceKind != (int)GpuSourceKind.Media || (layer.Flags & GpuLayerDescriptor.FlagVisible) == 0)
                continue;
            for (var u = 0; u < units && unitOf[i] < 0; u++)
            {
                ref var first = ref layers[firstLayer[u]];
                if (first.SourceId == layer.SourceId && first.SourcePathHash == layer.SourcePathHash && Math.Abs(first.MediaSeconds - layer.MediaSeconds) <= 1e-6)
                    unitOf[i] = u;
            }

            if (unitOf[i] < 0 && units < firstLayer.Length)
                (firstLayer[units], unitOf[i]) = (i, units++);
        }

        Span<int> quotas = stackalloc int[weights.Length];
        Span<int> load = stackalloc int[weights.Length];
        Span<int> owner = stackalloc int[units];
        DecodeStriping.Quotas(units, weights, quotas);
        load.Clear();
        owner.Fill(-1);
        for (var u = 0; u < units; u++)
        {
            if (_owners.TryGetValue(layers[firstLayer[u]].ClipKey, out var was) && was >= 0 && was < weights.Length && weights[was] > 0 && load[was] < quotas[was] + StickySlack)
                load[owner[u] = was]++;
        }

        for (var u = 0; u < units; u++)
        {
            if (owner[u] >= 0)
                continue;
            var best = DecodeStriping.PrimaryOwner;
            for (var o = 0; o < weights.Length; o++)
            {
                if (quotas[o] - load[o] > quotas[best] - load[best])
                    best = o;
            }

            load[owner[u] = best]++;
        }

        _next.Clear();
        var away = 0;
        for (var u = 0; u < units; u++)
        {
            _next[layers[firstLayer[u]].ClipKey] = owner[u];
            away += owner[u] > DecodeStriping.PrimaryOwner ? 1 : 0;
        }

        for (var i = 0; i < layers.Length; i++)
        {
            if (unitOf[i] >= 0 && owner[unitOf[i]] > DecodeStriping.PrimaryOwner)
                layers[i].Flags = DecodeStriping.WithLane(layers[i].Flags, owner[unitOf[i]] - 1);
        }

        _owners.Clear();
        foreach (var (key, value) in _next)
            _owners[key] = value;
        return away;
    }
}

/// <summary>
/// The primary's side of striping: a layer a healthy lane owns is not decoded here (no visible or play-ahead demand) while that lane keeps
/// delivering; a lane latched off, or a miss outlasting <see cref="MissMs"/> since the layer became the lane's or since its last handed-across
/// frame, decodes it here again at once. Exact-frame scenes (exports, captures, filmstrips) always decode locally.
/// </summary>
internal static class RemoteDecode
{
    /// <summary>How long a lane-owned layer may go without a handed-across frame before the primary decodes it itself, ms.</summary>
    public const int MissMs = 200;

    /// <summary>True when the layer's local decode demands are skipped. Ticks are Stopwatch ticks of <paramref name="frequency"/>. Pure.</summary>
    public static bool SkipsLocal(bool exactOnly, int lane, int healthyLanes, long ownedSince, long lastRemoteHit, long now, long frequency) =>
        !exactOnly && lane is >= 0 and < CrossAdapterContract.MaxLanes && (healthyLanes & (1 << lane)) != 0
        && now - Math.Max(ownedSince, lastRemoteHit) <= MissMs * frequency / 1000;
}
