namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 task 6: capability-gated fallbacks per feature -----
//
// Each next-gen path runs only where the device has it (NextGenCapability, probed) and falls back where it does not; HANDPEG_NEXTGEN_OFF
// forces chosen features onto their fallback on capable hardware too, so goldens and the test PCs exercise every fallback, and a field
// report can rule a path out without a new build. The gate sites ask Allows before using a path; the worker masks what it publishes.

/// <summary>The 6.0A5 paths that have a capability-gated fallback.</summary>
[Flags]
internal enum NextGenFeature
{
    None = 0,

    /// <summary>Native D3D12 Video VP9 Profile 0 / 2 decode; fallback: MfVideoDecoder (FFmpeg on a discrete card, else Media Foundation).</summary>
    Vp9 = 0x1,

    /// <summary>Native D3D12 Video AV1 Profile 0 decode (no native builder yet: always the fallback, MfVideoDecoder).</summary>
    Av1 = 0x2,

    /// <summary>D3D12 Video EstimateMotion optical flow; fallback: the shader flow solve (SceneRenderer.FlowOf).</summary>
    EstimateMotion = 0x4,

    /// <summary>Readback straight into the client's section (ID3D12Device3::OpenExistingHeapFromFileMapping); fallback: Packed (READBACK buffer, CPU rows).</summary>
    HeapFromFileMapping = 0x8,

    /// <summary>The worker's DirectComposition swap chain; fallback: the editor-side present (PresentMode.EditorCopy).</summary>
    Composition = 0x10,

    All = Vp9 | Av1 | EstimateMotion | HeapFromFileMapping | Composition,
}

internal static class NextGenGates
{
    /// <summary>Features forced onto their fallback: a comma list of vp9, av1, motion, heap, dcomp (or composition), or "all"; unset: none.</summary>
    public const string Variable = "HANDPEG_NEXTGEN_OFF";

    /// <summary>What this process forces off (read once at start: a gate never changes under a running decode or swap chain).</summary>
    public static NextGenFeature Off { get; } = Parse(Environment.GetEnvironmentVariable(Variable));

    /// <summary>True unless <paramref name="feature"/> is forced off (every bit of a combined feature must be allowed).</summary>
    public static bool Allows(NextGenFeature feature) => (Off & feature) == 0;

    /// <summary>Variable's value as features (case-insensitive; unknown names are ignored).</summary>
    public static NextGenFeature Parse(string? value)
    {
        var off = NextGenFeature.None;
        foreach (var part in (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            off |= part.ToLowerInvariant() switch
            {
                "all" => NextGenFeature.All,
                "vp9" => NextGenFeature.Vp9,
                "av1" => NextGenFeature.Av1,
                "motion" or "estimatemotion" => NextGenFeature.EstimateMotion,
                "heap" or "readback" => NextGenFeature.HeapFromFileMapping,
                "dcomp" or "composition" => NextGenFeature.Composition,
                _ => NextGenFeature.None,
            };
        }

        return off;
    }

    /// <summary>The capability bits of <paramref name="found"/> whose features <paramref name="off"/> leaves on (what the worker publishes).</summary>
    public static NextGenCapability Mask(NextGenCapability found, NextGenFeature off)
    {
        if ((off & NextGenFeature.Vp9) != 0)
            found &= ~(NextGenCapability.Vp9Decode | NextGenCapability.Vp9Profile2);
        if ((off & NextGenFeature.Av1) != 0)
            found &= ~NextGenCapability.Av1Decode;
        if ((off & NextGenFeature.EstimateMotion) != 0)
            found &= ~NextGenCapability.EstimateMotion;
        if ((off & NextGenFeature.HeapFromFileMapping) != 0)
            found &= ~NextGenCapability.HeapFromFileMapping;
        if ((off & NextGenFeature.Composition) != 0)
            found &= ~NextGenCapability.CompositionSwapChain;
        return found;
    }

    /// <summary><see cref="Mask(NextGenCapability, NextGenFeature)"/> with this process's <see cref="Off"/>.</summary>
    public static NextGenCapability Mask(NextGenCapability found) => Mask(found, Off);

    /// <summary>The path <paramref name="feature"/> falls back to (logs, the Settings readout, field reports).</summary>
    public static string FallbackOf(NextGenFeature feature) => feature switch
    {
        NextGenFeature.Vp9 or NextGenFeature.Av1 => "MfVideoDecoder (FFmpeg on a discrete card, else Media Foundation)",
        NextGenFeature.EstimateMotion => "the shader flow solve (FlowOf)",
        NextGenFeature.HeapFromFileMapping => "Packed readback (a READBACK buffer, rows copied by the CPU)",
        NextGenFeature.Composition => "the editor-side present (PresentMode.EditorCopy)",
        _ => "",
    };

    /// <summary>
    /// One line naming the path each feature takes on this device: on (its capability found and not forced off), or its fallback and why
    /// (forced off, or not found).
    /// </summary>
    public static string Describe(NextGenCapability found, NextGenFeature off)
    {
        (NextGenFeature Feature, NextGenCapability Bit, string Name)[] features =
        [
            (NextGenFeature.Vp9, NextGenCapability.Vp9Decode, "VP9"),
            (NextGenFeature.Av1, NextGenCapability.Av1Decode, "AV1"),
            (NextGenFeature.EstimateMotion, NextGenCapability.EstimateMotion, "EstimateMotion"),
            (NextGenFeature.HeapFromFileMapping, NextGenCapability.HeapFromFileMapping, "readback heap"),
            (NextGenFeature.Composition, NextGenCapability.CompositionSwapChain, "DComp"),
        ];
        return string.Join("; ", features.Select(f =>
            (off & f.Feature) != 0 ? $"{f.Name}: off -> {FallbackOf(f.Feature)}"
            : (found & f.Bit) != 0 ? $"{f.Name}: on"
            : $"{f.Name}: not found -> {FallbackOf(f.Feature)}"));
    }
}
