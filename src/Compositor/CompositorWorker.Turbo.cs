using System.Runtime.InteropServices;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

/// <summary>What a compositor-worker process runs as (published in <see cref="MultiGpuControl.WorkerRoleWord"/>).</summary>
internal enum CompositorWorkerRole
{
    /// <summary>The viewport, strip, export or test compositor (every worker before Pass 6.0B2).</summary>
    Compositor = 0,

    /// <summary>
    /// An isolated Track 2+ decode worker on a secondary or integrated GPU (<see cref="CompositorWorker.CrossAdapterOption"/>): it decodes
    /// and hands NV12 frames across to its primary's FrameCache (CrossAdapterContract, CrossAdapterSlots). Its faults end only itself.
    /// </summary>
    CrossAdapterDecode = 1,
}

// ----- Pass 6.0B2: the Scrub Turbo plan and the cross-adapter seams (ScrubTurbo.cs, MultiGpu.cs) -----
//
// Wave 0 owns the plan, its control words and the loop's calls; the partial methods below are the Wave 1 seams (implemented in new
// CompositorWorker partial files beside the DecoderPool / FrameCache / Dx12Device work). Unimplemented, each is a no-op, which is exactly
// the pre-6.0B2 behaviour: no cross-adapter worker, no adopted frames, the frame commit barrier as it was.

public static unsafe partial class CompositorWorker
{
    /// <summary>
    /// Runs the process as an isolated Track 2+ decode worker (<see cref="CompositorWorkerRole.CrossAdapterDecode"/>), followed by the
    /// primary worker's base name and the lane: HandPeg.exe --compositor-worker &lt;base&gt; &lt;adapter&gt; --cross-adapter &lt;primary base&gt; &lt;lane&gt;.
    /// </summary>
    public const string CrossAdapterOption = "--cross-adapter";

    /// <summary>The longest wait between turns while key-frame-only scrubbing, so the snap to the exact frame lands on its dwell, ms.</summary>
    internal const int TurboSnapPollMs = 5;

    /// <summary>The role the command line asks for. Pure.</summary>
    internal static CompositorWorkerRole RoleOf(string[] args) =>
        OptionValue(args, CrossAdapterOption).Length > 0 ? CompositorWorkerRole.CrossAdapterDecode : CompositorWorkerRole.Compositor;

    /// <summary>
    /// The drawn scene's turbo plan. Compositor thread only: written by <see cref="PlanTurbo"/> before RenderScene (and by the snap), read by
    /// DecoderPool's demands and SceneRenderer while it draws; decode lanes get what they need through their demands.
    /// </summary>
    internal static TurboPlan Turbo
    {
        get => _session?.Turbo ?? TurboPlan.None;
        private set => Session.Turbo = value;
    }

    /// <summary>
    /// Wave 1 (task 2a): runs the isolated Track 2+ decode worker (CompositorWorker.CrossAdapter.cs) and sets <paramref name="exitCode"/>.
    /// Unimplemented, a --cross-adapter worker exits with <see cref="CompositorProtocol.BadControlPlaneExitCode"/> (the editor falls back).
    /// </summary>
    static partial void RunCrossAdapterDecode(string[] args, ref int exitCode);

    /// <summary>
    /// Wave 1 (task 2a): adopts every slot a secondary worker handed across (CrossAdapterSlots.TryRead, then its shared fence) into the
    /// primary FrameCache without blocking, counting them in <paramref name="arrived"/> and publishing the CrossAdapter* words.
    /// </summary>
    static partial void DrainCrossAdapter(CompositorSharedMemory shared, DecoderPool decoders, ref int arrived);

    /// <summary>
    /// Wave 1 (task 3): with <see cref="ProgressivePresentation.Presents"/> true, clears <paramref name="held"/> when every visible layer has
    /// a drawable frame (none awaits its source stamp), so a scrubbed multi-video picture refines in place instead of being withheld.
    /// </summary>
    static partial void PresentProgressively(DecoderPool decoders, ref bool held);

    /// <summary>
    /// Plans a new scene before it draws: the scrub velocity gate and adaptive dwell (key frames only while whipping a stack of two or
    /// more videos), and, while scrubbing, the bottom layers an opaque full-frame layer hides (never for exact frames or a 3D view).
    /// </summary>
    private static void PlanTurbo(CompositorSharedMemory shared, int slot, DecoderPool decoders, long now)
    {
        ref var control = ref shared.Control;
        ref var header = ref shared.SceneHeader(slot);
        var disabled = MultiGpuControl.Disabled(ref control);
        var count = Math.Clamp(header.ActiveLayerCount, 0, CompositorProtocol.MaxLayers);
        var layers = MemoryMarshal.CreateReadOnlySpan(ref shared.Layer(slot, 0), count);
        var videos = 0;
        foreach (ref readonly var layer in layers)
        {
            if (layer.SourceKind == (int)GpuSourceKind.Media && (layer.Flags & GpuLayerDescriptor.FlagVisible) != 0)
                videos++;
        }

        var s = Session;
        var exact = (header.Flags & FrameSceneHeader.FlagExactFrames) != 0;
        var scrubbing = (header.Flags & FrameSceneHeader.FlagScrubbing) != 0 && !exact;
        var mode = s.Scrub.Observe(header.PlayheadSeconds, now, scrubbing, exact, videos, decoders.LastExactLatencyMs);
        var occluded = scrubbing && (disabled & TurboDisableBits.OcclusionCulling) == 0
            ? OcclusionCulling.HiddenBelow(layers, header.CanvasWidth, header.CanvasHeight, header.ViewMode == 0)
            : 0;
        Turbo = new(mode, s.Scrub.DwellMs, occluded, scrubbing, disabled, s.Scrub.Velocity);

        if (Turbo.KeyframeOnly)
            s.KeyframeScrubFrames++;
        for (var i = 0; i < occluded; i++)
        {
            if (layers[i].SourceKind == (int)GpuSourceKind.Media && (layers[i].Flags & GpuLayerDescriptor.FlagVisible) != 0)
                s.OccludedSkips++;
        }
    }

    /// <summary>True (once) when key-frame-only scrubbing rested its dwell: the plan drops to Exact and the caller redraws the exact frame.</summary>
    private static bool TurboSnapDue(long now)
    {
        if (!Session.Scrub.SnapDue(now))
            return false;
        Turbo = Turbo with { Mode = ScrubTurboMode.Exact, Velocity = 0 };
        return true;
    }

    /// <summary>The turn's wait, shortened to <see cref="TurboSnapPollMs"/> while key-frame-only scrubbing (the snap is due within its dwell).</summary>
    private static int TurboWait(int waitMs) => Turbo.KeyframeOnly ? Math.Min(waitMs, TurboSnapPollMs) : waitMs;

    /// <summary>The withheld picture is shown progressively when the plan allows it and Wave 1's check finds every layer drawable.</summary>
    private static bool HoldAfterTurbo(DecoderPool decoders, bool held, bool exactFrames)
    {
        if (held && ProgressivePresentation.Presents(Turbo, exactFrames))
            PresentProgressively(decoders, ref held);
        return held;
    }

    /// <summary>Adopts frames handed across when the editor enabled the cross-adapter decode; true when any arrived.</summary>
    private static bool CrossAdapterTurn(CompositorSharedMemory shared, DecoderPool decoders)
    {
        if ((MultiGpuControl.Enabled(ref shared.Control) & MultiGpuEnableBits.CrossAdapterDecode) == 0)
            return false;
        var arrived = 0;
        DrainCrossAdapter(shared, decoders, ref arrived);
        return arrived > 0;
    }

    /// <summary>Publishes the plan and its counters (worker words of <see cref="MultiGpuControl"/>).</summary>
    private static void PublishTurbo(ref ControlBlock control)
    {
        var plan = Turbo;
        var state = (plan.KeyframeOnly ? TurboStateBits.KeyframeOnly : 0) | (plan.OccludedBelow > 0 ? TurboStateBits.Occluded : 0)
                    | (ProgressivePresentation.Presents(plan, exactFrames: false) ? TurboStateBits.Progressive : 0);
        Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.TurboState), (int)state);
        Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.ScrubDwellMs), plan.DwellMs);
        Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.OccludedBelow), plan.OccludedBelow);
        Volatile.Write(ref MultiGpuControl.Float(ref control, MultiGpuControl.ScrubVelocity), (float)plan.Velocity);
        Volatile.Write(ref MultiGpuControl.Long(ref control, MultiGpuControl.KeyframeScrubFrames), Session.KeyframeScrubFrames);
        Volatile.Write(ref MultiGpuControl.Long(ref control, MultiGpuControl.OccludedSkips), Session.OccludedSkips);
    }

    /// <summary>
    /// F17: hands the editor's Decode Lanes Override (MultiGpuControl.DecodeLanesOverride, written before the worker starts) to the device's
    /// queue selection (Dx12Device.NextVideoDecode) and publishes the lanes in use; before any decoder is made.
    /// </summary>
    private static void ApplyDecodeLanes(ref ControlBlock control, GpuDevice gpu)
    {
        if (gpu.D3D12 is { } device)
            device.DecodeLanesOverride = Volatile.Read(ref MultiGpuControl.Int(ref control, MultiGpuControl.DecodeLanesOverride));
        PublishDecodeLanes(ref control, gpu);
    }

    /// <summary>F17: the VideoDecode queues in use (Dx12Device.DecodeLanes: the override, a sticky step-down, AMD VCN's one queue); 0 without D3D12.</summary>
    private static void PublishDecodeLanes(ref ControlBlock control, GpuDevice gpu) =>
        Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.DecodeLanesActive), gpu.D3D12 is { Capabilities.VideoDecode: true } device ? device.DecodeLanes : 0);

    /// <summary>A starting worker plans from nothing (a respawned standby inherits no scrub state).</summary>
    private static void ResetTurbo()
    {
        var s = Session;
        s.Scrub.Reset();
        Turbo = TurboPlan.None;
        (s.KeyframeScrubFrames, s.OccludedSkips) = (0, 0);
    }
}
