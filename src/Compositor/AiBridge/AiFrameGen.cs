using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.AiBridge;

// ----- RIFE frame generation: the ring and the per-frame engine choice (Pass 6.0B Wave 0 spine) -----
//
// Smooth Slow-Mo's "rife" engine (AppSettings.FrameInterpolationEngine). The compositor worker makes a second shared heap beside the AI
// ring (AiWorkerProtocol.RifeRingHeap, RifeRingLayout) on its adapter: per slot the two frames (NCHW FP16), the timestep plane and the
// in-between picture. It packs a slot on BackgroundCompute and signals RifeInputFence; HandPeg.AiWorker.exe GPU-waits, runs RIFE and
// signals RifeOutputFence; the compositor's unpack waits GPU-side. The preview never waits on RIFE: live frames take it only while it
// fits the frame budget (RifeGovernor) and otherwise draw the shader's in-between for that frame (no dropped frame); paused frames and
// exports wait for the exact RIFE picture (FrameGenPath.RifeExact, bounded by ExactTimeoutMilliseconds, then the shader).

/// <summary>
/// The RIFE ring's layout at inference size W x H (multiples of <see cref="Multiple"/>): <see cref="Slots"/> slots, each part 64 KB aligned:
/// <code>
///   FrameA    NCHW FP16, 3 x H x W   the frame before the in-between time (the compositor's packer, display gamma)
///   FrameB    NCHW FP16, 3 x H x W   the frame after it
///   Timestep  FP16, 1 x H x W        the in-between phase t (0..1), every element
///   Output    NCHW FP16, 3 x H x W   the in-between picture the worker writes
/// </code>
/// </summary>
internal readonly record struct RifeRingLayout(int Width, int Height)
{
    /// <summary>One slot being packed, one in inference, one being unpacked.</summary>
    public const int Slots = 3;

    /// <summary>RIFE's pyramid needs sizes that are multiples of 32.</summary>
    public const int Multiple = 32;

    /// <summary>Live preview's pixel cap (1024 x 576 for 16:9) and an export's (UHD).</summary>
    public const long LivePixels = 1024 * 576, ExportPixels = 3840L * 2176;

    private const ulong Align = D3D12.PlacementAlignment;

    private ulong Pixels => (ulong)Math.Max(Width, 1) * (ulong)Math.Max(Height, 1);

    private static ulong Round(ulong bytes) => (bytes + Align - 1) & ~(Align - 1);

    public ulong FrameBytes => Round(3 * Pixels * 2);

    public ulong TimestepBytes => Round(Pixels * 2);

    public ulong OutputBytes => Round(3 * Pixels * 2);

    public ulong SlotBytes => 2 * FrameBytes + TimestepBytes + OutputBytes;

    public ulong HeapBytes => SlotBytes * Slots;

    public ulong FrameAOffset(int slot) => (ulong)Wrap(slot) * SlotBytes;

    public ulong FrameBOffset(int slot) => FrameAOffset(slot) + FrameBytes;

    public ulong TimestepOffset(int slot) => FrameBOffset(slot) + FrameBytes;

    public ulong OutputOffset(int slot) => TimestepOffset(slot) + TimestepBytes;

    /// <summary>The slot a RifeInputFence value uses.</summary>
    public static int SlotOf(ulong frame) => (int)(frame % Slots);

    /// <summary>
    /// The inference size for a source: scaled down (aspect kept) to at most <paramref name="maxPixels"/>, never up, then each side
    /// rounded to the nearest multiple of 32 (at least 32).
    /// </summary>
    public static RifeRingLayout For(int sourceWidth, int sourceHeight, long maxPixels)
    {
        double w = Math.Max(sourceWidth, 1), h = Math.Max(sourceHeight, 1);
        var scale = Math.Min(1, Math.Sqrt(Math.Max(maxPixels, 1) / (w * h)));
        static int Snap(double side) => Math.Max(Multiple, (int)Math.Round(side / Multiple, MidpointRounding.AwayFromZero) * Multiple);
        return new RifeRingLayout(Snap(w * scale), Snap(h * scale));
    }

    private static int Wrap(int slot) => ((slot % Slots) + Slots) % Slots;
}

/// <summary>What the frame is drawn for.</summary>
internal enum FrameGenMode
{
    Live = 0,
    Paused = 1,
    Export = 2,
}

/// <summary>How a Smooth Slow-Mo in-between is made for one frame.</summary>
internal enum FrameGenPath
{
    /// <summary>The built-in optical-flow shader (PSFlowInterpolate).</summary>
    Shader = 0,

    /// <summary>Optical-flow hardware (listed, disabled until a vendor path ships).</summary>
    Vendor = 1,

    /// <summary>RIFE, asynchronously: the result is drawn when ready, else the shader's for that frame.</summary>
    Rife = 2,

    /// <summary>RIFE, waited for (paused frames and exports), bounded by <see cref="FrameGeneration.ExactTimeoutMilliseconds"/>.</summary>
    RifeExact = 3,
}

internal static class FrameGeneration
{
    /// <summary>The share of the frame interval RIFE may take live (the rest is the compositor's).</summary>
    public const double BudgetShare = 0.75;

    /// <summary>Live RIFE pauses this long after a result came too late.</summary>
    public const long CoolDownMilliseconds = 2000;

    /// <summary>The longest a paused frame or an export frame waits for RIFE before drawing the shader's in-between.</summary>
    public const int ExactTimeoutMilliseconds = 2000;

    /// <summary>
    /// Exports wait on RIFE in <see cref="ExactTimeoutMilliseconds"/> windows for as long as the worker's heartbeat advances (never the
    /// shader for a frame only because a card is slow or still compiling), at most this long per frame.
    /// </summary>
    public const int ExportCeilingMilliseconds = 120_000;

    /// <summary>A known engine name, else "auto".</summary>
    public static string Normalize(string? engine) => engine is { } e && AppSettings.FrameInterpolationEngines.Contains(e) ? e : AppSettings.InterpolationAuto;

    /// <summary>
    /// The path for one in-between frame. "rife": the shader whenever RIFE is not ready (AI off, worker lost or in Fallback, model not
    /// downloaded); exact RIFE when paused or exporting; live RIFE only when <paramref name="liveFits"/> (RifeGovernor.LiveAllowed),
    /// else the shader. "vendor": the hardware when usable, else the shader. "auto" and "shader": the shader (Auto never starts the AI worker).
    /// </summary>
    public static FrameGenPath Choose(string? engine, FrameGenMode mode, bool rifeReady, bool liveFits, bool vendorUsable) => Normalize(engine) switch
    {
        AppSettings.InterpolationRife when !rifeReady => FrameGenPath.Shader,
        AppSettings.InterpolationRife when mode != FrameGenMode.Live => FrameGenPath.RifeExact,
        AppSettings.InterpolationRife => liveFits ? FrameGenPath.Rife : FrameGenPath.Shader,
        AppSettings.InterpolationVendor => vendorUsable ? FrameGenPath.Vendor : FrameGenPath.Shader,
        _ => FrameGenPath.Shader,
    };
}

/// <summary>
/// Live RIFE's budget keeper (one per compositor, mutated on its render thread only): an exponential average of RIFE's latency, and a
/// cool-down after a result that came too late, so live playback never flickers between engines frame by frame.
/// </summary>
internal struct RifeGovernor
{
    /// <summary>Weight of the newest latency in the average.</summary>
    public const double Smoothing = 0.2;

    private double _latency;
    private long _coolUntil;
    private bool _measured;

    /// <summary>The averaged RIFE latency in ms (NaN before the first result).</summary>
    public readonly double LatencyMs => _measured ? _latency : double.NaN;

    /// <summary>Records a RIFE result: its latency and whether it arrived for its frame (a late one starts the cool-down).</summary>
    public void Observe(double milliseconds, bool onTime, long now)
    {
        if (double.IsFinite(milliseconds) && milliseconds >= 0)
        {
            _latency = _measured ? _latency + (milliseconds - _latency) * Smoothing : milliseconds;
            _measured = true;
        }

        if (!onTime)
            _coolUntil = now + FrameGeneration.CoolDownMilliseconds;
    }

    /// <summary>
    /// True when live RIFE fits a frame interval of <paramref name="budgetMs"/>: outside a cool-down, and either not measured yet (the
    /// first results measure it) or averaging within <see cref="FrameGeneration.BudgetShare"/> of the interval.
    /// </summary>
    public readonly bool LiveAllowed(double budgetMs, long now) =>
        now >= _coolUntil && double.IsFinite(budgetMs) && budgetMs > 0 && (!_measured || _latency <= budgetMs * FrameGeneration.BudgetShare);

    /// <summary>Forgets the measurements (a new worker, another inference size).</summary>
    public void Reset() => this = default;
}
