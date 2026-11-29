namespace HandPegApp.Compositor;

// ----- Fast GOP seek catch-up (D3D12VideoDecoder) -----
// During a long-GOP seek catch-up on interactive ruler jumps and cut entries (never exact-frame exports/captures/AvSync),
// discardable non-reference pictures strictly before the target safety window are never submitted to the VideoDecode queue:
//   - H.264 (ITU-T H.264 §7.4.1): nal_ref_idc == 0 (never referenced by any picture, no MMCO, no DPB reference marking;
//     frame_num state still advances via AdvanceFrameNum).
//   - HEVC (ITU-T H.265 §7.4.2.2): sub-layer non-reference VCL NAL types 0, 2, 4, 6, 8 (TRAIL_N, TSA_N, STSA_N, RADL_N, RASL_N)
//     at the sequence's highest temporal sub-layer (TemporalId >= MaxSubLayers - 1), where no picture of equal or higher
//     TemporalId can reference them; RPS DPB unref marking still runs first so DPB reference state stays 100% spec-exact.
// Additionally, the landing key frame right after a Flush is mathematically the minimum output POC of its epoch (leading
// pictures with poc < _landingPoc are already discarded), so it is bumped straight to _ready in 1 decode instead of waiting
// for _reorder extra frames.
internal sealed unsafe partial class D3D12VideoDecoder
{
    /// <summary>Minimum frames kept decoded before a seek target during GOP catch-up (preserves immediate step-back and VFR cover).</summary>
    internal const int CatchUpSafetyFrames = 4;

    /// <summary>Minimum seconds kept decoded before a seek target during GOP catch-up.</summary>
    internal const double CatchUpSafetySeconds = 0.15;

    private long _landingTime = long.MinValue;
    private long _skipBeforeTicks = long.MinValue;
    private long _maxSkippedTime = long.MinValue;

    /// <summary>Discardable non-reference pictures skipped during GOP seek catch-up (diagnostics / goldens).</summary>
    public int PicturesSkipped { get; private set; }

    /// <summary>Highest container timestamp (100 ns) of any picture skipped since the last Flush (<see cref="long.MinValue"/> when none).</summary>
    internal long MaxSkippedTime => _maxSkippedTime;

    /// <summary>
    /// Computes the catch-up cutoff time (file seconds) before which discardable non-reference pictures may be skipped for a seek to
    /// <paramref name="targetSeconds"/>; returns <see cref="double.NegativeInfinity"/> when the target is already within the safety window.
    /// </summary>
    internal static double SkipCutoffSeconds(double targetSeconds, double frameDuration)
    {
        if (!double.IsFinite(targetSeconds) || targetSeconds <= 0)
            return double.NegativeInfinity;
        var frame = double.IsFinite(frameDuration) && frameDuration > 0 ? frameDuration : 1.0 / 30.0;
        var margin = Math.Max(frame * CatchUpSafetyFrames, CatchUpSafetySeconds);
        var cutoff = targetSeconds - margin;
        return cutoff > 0 ? cutoff : double.NegativeInfinity;
    }

    /// <summary>
    /// True when an H.264 access unit is a discardable non-reference picture strictly between the seek-landing key frame and
    /// <paramref name="skipBeforeTicks"/>. Pure; verified by goldens.
    /// </summary>
    internal static bool CanSkipH264(int nalRefIdc, bool isKey, bool afterFlush, long time, long landingTime, long skipBeforeTicks) =>
        !afterFlush && !isKey && nalRefIdc == 0 && skipBeforeTicks != long.MinValue && landingTime != long.MinValue
        && time > landingTime && time < skipBeforeTicks;

    /// <summary>
    /// True when an HEVC access unit is a globally non-reference picture (even VCL NAL type 0..8 at the highest temporal sub-layer,
    /// so neither same-layer nor higher-layer pictures can reference it) strictly between the landing IRAP and
    /// <paramref name="skipBeforeTicks"/>. Pure; verified by goldens.
    /// </summary>
    internal static bool CanSkipHevc(int nalType, int temporalId, int maxSubLayers, bool isIrap, bool afterFlush, long time, long landingTime, long skipBeforeTicks) =>
        !afterFlush && !isIrap && nalType is >= 0 and <= 8 && (nalType & 1) == 0 && temporalId >= Math.Max(maxSubLayers - 1, 0)
        && skipBeforeTicks != long.MinValue && landingTime != long.MinValue && time > landingTime && time < skipBeforeTicks;

    private void NoteSkippedPicture(long time)
    {
        PicturesSkipped++;
        if (time > _maxSkippedTime)
            _maxSkippedTime = time;
    }

    private void ResetCatchUp()
    {
        _landingTime = long.MinValue;
        _skipBeforeTicks = long.MinValue;
        _maxSkippedTime = long.MinValue;
    }
}
