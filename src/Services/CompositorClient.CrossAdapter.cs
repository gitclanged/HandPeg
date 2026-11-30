using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using HandPegApp.Compositor;

namespace HandPegApp.Services;

// ----- Pass 6.0B2 (A1-1) / Pass 6.0.3: the isolated decode lane workers beside the player's -----
//
// With Track 2+ decode offloaded (CompositorMultiGpu.DecodeLanes: every unfaulted Tier 2 card and, opted in with 16 GB free, the Tier 3
// iGPU, up to CrossAdapterContract.MaxLanes), the player's client starts one producer worker per lane on its card (CompositorWorker
// --cross-adapter, lane n) with a control plane of its own, and mirrors the player's source table into each. Pass 6.0.3: every published
// scene's visible videos are striped by weight over the Compositor GPU and the running lanes (DecodeStripeAssigner, sticky per clip), each
// layer's lane is written into its flags before the player's slot is handed over, and each producer gets only its own layers. Each turn the
// supervisor checks every producer: one that exits, fails or stops beating has its card latched off for the session (MultiGpuFaults, no
// restart), its layers are striped over the rest from the next scene, and the player stops taking part once no lane runs. The primary's
// inbox latches a lane off on its own too (CompositorWorker.CrossAdapter.cs) and decodes that lane's layers itself.

public sealed partial class CompositorClient
{
    /// <summary>Test seam: lane 0's producer arguments for (its own base name, the player's base name) instead of the Multi-GPU policy's.</summary>
    internal static Func<string, string, IReadOnlyList<string>?>? CrossAdapterForTests { get; set; }

    /// <summary>Test seam (Pass 6.0.3): each lane's producer arguments for (lane, its own base name, the player's base name); null skips a lane.</summary>
    internal static Func<int, string, string, IReadOnlyList<string>?>? CrossAdapterLanesForTests { get; set; }

    // Volatile slots: the supervisor retires a lane while the publishing thread mirrors into it (a retired producer's mapping stays until Close).
    private readonly CrossAdapterProducer?[] _producers = new CrossAdapterProducer?[CrossAdapterContract.MaxLanes];
    private readonly int[] _laneWeights = new int[CrossAdapterContract.MaxLanes];
    private readonly List<CrossAdapterProducer> _retiredProducers = [];
    private readonly DecodeStripeAssigner _striping = new();
    private bool _player;

    /// <summary>The first running decode lane worker's process id (0: none).</summary>
    internal int CrossAdapterProcessId
    {
        get
        {
            for (var lane = 0; lane < _producers.Length; lane++)
            {
                if (Volatile.Read(ref _producers[lane]) is { } producer)
                    return producer.Process.ProcessId;
            }

            return 0;
        }
    }

    /// <summary>The frames lane <paramref name="lane"/>'s worker has handed across (its CrossAdapterFrames word; 0 without a worker).</summary>
    internal long CrossAdapterPublished(int lane) => lane is >= 0 and < CrossAdapterContract.MaxLanes && Volatile.Read(ref _producers[lane]) is { } producer
        ? Volatile.Read(ref MultiGpuControl.Long(ref producer.Shared.Control, MultiGpuControl.CrossAdapterFrames))
        : 0;

    /// <summary>The decode lane workers running now.</summary>
    internal int CrossAdapterLanes => _producers.Count(p => p is not null);

    /// <summary>The striping owner (0: the Compositor GPU, n + 1: lane n) of the clip <paramref name="clipKey"/> in the last published scene.</summary>
    internal int StripeOwnerOf(long clipKey) => _striping.OwnerOf(clipKey);

    // Constructor, after CompositorMultiGpu.Apply (or with the test seam): one producer per resolved lane when the player's worker was given the
    // decode bit; when none starts the bit is cleared, so the primary never polls for a ring nobody makes.
    private void StartCrossAdapter()
    {
        ref var control = ref _shared.Control;
        if (CrossAdapterForTests is not null || CrossAdapterLanesForTests is not null)
            _ = Interlocked.Or(ref MultiGpuControl.Int(ref control, MultiGpuControl.MultiGpuEnable), (int)MultiGpuEnableBits.CrossAdapterDecode);
        if ((MultiGpuControl.Enabled(ref control) & MultiGpuEnableBits.CrossAdapterDecode) == 0)
            return;
        if (CrossAdapterLanesForTests is { } lanes)
        {
            for (var lane = 0; lane < CrossAdapterContract.MaxLanes; lane++)
                StartLane(lane, lanes(lane, BaseName + ".xa" + lane.ToString(CultureInfo.InvariantCulture), BaseName), DecodeStriping.DiscreteWeight);
        }
        else if (CrossAdapterForTests is { } forced)
        {
            StartLane(0, forced(BaseName + ".xa0", BaseName), DecodeStriping.DiscreteWeight);
        }
        else
        {
            foreach (var lane in CompositorMultiGpu.DecodeLanes())
                StartLane(lane.Lane, CompositorMultiGpu.CrossAdapterArguments(BaseName + ".xa" + lane.Lane.ToString(CultureInfo.InvariantCulture), BaseName, lane.Lane, lane.Member.Adapter.Index), lane.Weight);
        }

        if (CrossAdapterLanes == 0)
            StopTakingPart();
    }

    private void StartLane(int lane, IReadOnlyList<string>? arguments, int weight)
    {
        if (arguments is null || lane is < 0 or >= CrossAdapterContract.MaxLanes)
            return;
        var own = BaseName + ".xa" + lane.ToString(CultureInfo.InvariantCulture);
        if (CrossAdapterProducer.Start(own, lane, string.Join(' ', arguments) + FfmpegArguments()) is { } producer)
            (_producers[lane], _laneWeights[lane]) = (producer, weight);
    }

    // The player's worker stops adopting (and polling for) handed-across frames.
    private void StopTakingPart() =>
        _ = Interlocked.And(ref MultiGpuControl.Int(ref _shared.Control, MultiGpuControl.MultiGpuEnable), ~(int)MultiGpuEnableBits.CrossAdapterDecode);

    // Publish, before the player's slot is handed over: the scene's videos striped over the Compositor GPU and the running lanes (each layer's
    // lane in its flags), then each lane's own layers mirrored to its producer; the player's video count goes to the WorkScheduler.
    private void MirrorCrossAdapter()
    {
        var slot = _shared.WriterSlot;
        var count = Math.Clamp(_shared.SceneHeader(slot).ActiveLayerCount, 0, CompositorProtocol.MaxLayers);
        var layers = MemoryMarshal.CreateSpan(ref _shared.Layer(slot, 0), count);
        if (_player)
        {
            var videos = 0;
            foreach (ref readonly var layer in layers)
                videos += layer.SourceKind == (int)GpuSourceKind.Media && (layer.Flags & GpuLayerDescriptor.FlagVisible) != 0 ? 1 : 0;
            WorkScheduler.NoteVideoStreams(videos);
        }

        Span<int> weights = stackalloc int[CrossAdapterContract.MaxLanes + 1];
        weights[DecodeStriping.PrimaryOwner] = DecodeStriping.DiscreteWeight;
        var any = false;
        for (var lane = 0; lane < _producers.Length; lane++)
        {
            var running = Volatile.Read(ref _producers[lane]) is not null;
            weights[lane + 1] = running ? Math.Max(_laneWeights[lane], 1) : 0;
            any |= running;
        }

        if (!any)
            return;
        _ = _striping.Assign(layers, weights);
        for (var lane = 0; lane < _producers.Length; lane++)
            Volatile.Read(ref _producers[lane])?.Mirror(_shared);
    }

    private void MirrorSource(int id, string path, int streamIndex)
    {
        for (var lane = 0; lane < _producers.Length; lane++)
            Volatile.Read(ref _producers[lane])?.SetSource(id, path, streamIndex);
    }

    private void MirrorClearSource(int id)
    {
        for (var lane = 0; lane < _producers.Length; lane++)
            Volatile.Read(ref _producers[lane])?.ClearSource(id);
    }

    // Supervisor turn: a producer that is gone latches its card off for the session (it is never started again); the player stops taking
    // part once no lane runs.
    private void SuperviseCrossAdapter()
    {
        var stopped = false;
        for (var lane = 0; lane < _producers.Length; lane++)
        {
            if (Volatile.Read(ref _producers[lane]) is not { } producer || producer.Gone() is not { } why)
                continue;
            var luid = Volatile.Read(ref producer.Shared.Control.AdapterLuid);
            if (luid == 0)
                luid = CompositorMultiGpu.DecodeLanes().FirstOrDefault(l => l.Lane == lane).Member.Adapter.Luid;
            if (luid != 0)
            {
                var detail = "the decode lane " + lane.ToString(CultureInfo.InvariantCulture) + " worker " + why;
                if (producer.IsCrossAdapterRefusal(why))
                    _ = MultiGpuFaults.Latch(luid, GpuWorkload.TrackDecode, detail);
                else
                    _ = MultiGpuFaults.Latch(luid, detail);
            }
            Volatile.Write(ref _producers[lane], null);
            producer.End();
            lock (_gate)
                _retiredProducers.Add(producer);
            stopped = true;
            AppLog.Write(string.Create(CultureInfo.InvariantCulture, $"Compositor: the decode lane {lane} worker {why}; its tracks decode on the other GPUs for this session."));
        }

        if (stopped && CrossAdapterLanes == 0)
            StopTakingPart();
    }

    // Close: every producer ends (asked, then killed); its mapping goes only when the caller's threads are done with it.
    private void CloseCrossAdapter(bool keepMemory)
    {
        List<CrossAdapterProducer> all = [];
        for (var lane = 0; lane < _producers.Length; lane++)
        {
            if (Interlocked.Exchange(ref _producers[lane], null) is { } producer)
                all.Add(producer);
        }

        lock (_gate)
        {
            all.AddRange(_retiredProducers);
            _retiredProducers.Clear();
        }

        foreach (var producer in all)
        {
            producer.End();
            if (!keepMemory)
                producer.Dispose();
        }
    }

    /// <summary>A decode lane worker's control plane, its wake event and its process.</summary>
    private sealed class CrossAdapterProducer : IDisposable
    {
        /// <summary>A producer whose heartbeat stands still this long while ready is taken as hung (its decode lanes stop it, F11).</summary>
        private const double StallSeconds = 10;

        private readonly int[] _generations = new int[CompositorProtocol.MaxSources];
        private readonly int _lane;
        private long _sequence, _lastBeat = -1, _beatSince = Stopwatch.GetTimestamp();
        private int _lastMirrored = -1;

        private CrossAdapterProducer(CompositorSharedMemory shared, EventWaitHandle wake, WorkerProcess process, int lane) =>
            (Shared, Wake, Process, _lane) = (shared, wake, process, lane);

        public CompositorSharedMemory Shared { get; }

        public EventWaitHandle Wake { get; }

        public WorkerProcess Process { get; }

        public static CrossAdapterProducer? Start(string baseName, int lane, string arguments)
        {
            CompositorSharedMemory? shared = null;
            EventWaitHandle? wake = null;
            try
            {
                shared = CompositorSharedMemory.Create(baseName);
                wake = new EventWaitHandle(false, EventResetMode.AutoReset, CompositorProtocol.WakeEvent(baseName));
                var process = WorkerProcess.Start(arguments, readOutput: false);
                AppLog.Write(string.Create(CultureInfo.InvariantCulture, $"Compositor: the decode lane {lane} worker started (process {process.ProcessId})."));
                return new CrossAdapterProducer(shared, wake, process, lane);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                AppLog.Write("Compositor: a decode lane worker could not start", ex);
                wake?.Dispose();
                shared?.Dispose();
                return null;
            }
        }

        /// <summary>Mirrors a source-table entry (the same seqlock as the player's; no I-frame section: the producer probes the file).</summary>
        public void SetSource(int id, string path, int streamIndex)
        {
            ref var entry = ref Shared.Source(id);
            var generation = ++_generations[id];
            Interlocked.Exchange(ref entry.Generation, 0);
            entry.Kind = (int)GpuSourceKind.Media;
            entry.StreamIndex = streamIndex;
            entry.IFrameCount = 0;
            entry.PathHash = CompositorSharedMemory.PathHash(path);
            CompositorSharedMemory.WriteString(entry.Path, path);
            Volatile.Write(ref entry.Generation, generation);
            Interlocked.Increment(ref Shared.Control.SourcesVersion);
        }

        public void ClearSource(int id)
        {
            Volatile.Write(ref Shared.Source(id).Generation, 0);
            Interlocked.Increment(ref Shared.Control.SourcesVersion);
        }

        /// <summary>
        /// Publishes the player's scene (in <paramref name="player"/>'s writer slot, its layers already striped) to the producer with only the
        /// visible videos its lane decodes, and wakes it; a scene with none after one with none is not sent again.
        /// </summary>
        public void Mirror(CompositorSharedMemory player)
        {
            var from = player.WriterSlot;
            ref var header = ref player.SceneHeader(from);
            var to = Shared.WriterSlot;
            var count = Math.Clamp(header.ActiveLayerCount, 0, CompositorProtocol.MaxLayers);
            var kept = 0;
            for (var i = 0; i < count; i++)
            {
                ref var layer = ref player.Layer(from, i);
                if (layer.SourceKind == (int)GpuSourceKind.Media && (layer.Flags & GpuLayerDescriptor.FlagVisible) != 0 && DecodeStriping.LaneOf(layer.Flags) == _lane)
                    Shared.Layer(to, kept++) = layer;
            }

            if (kept == 0 && _lastMirrored == 0)
                return;
            _lastMirrored = kept;
            ref var target = ref Shared.SceneHeader(to);
            target = header;
            target.ActiveLayerCount = kept;
            target.FrameSequenceNumber = ++_sequence;
            Shared.Publish();
            Wake.Set();
        }

        /// <summary>Why the producer is gone (it exited, failed, lost its device or stopped beating while ready), else null.</summary>
        public string? Gone()
        {
            if (Process.HasExited)
                return string.Create(CultureInfo.InvariantCulture, $"exited (0x{Process.ExitCode:X})");
            var state = (CompositorWorkerState)Volatile.Read(ref Shared.Control.WorkerState);
            if (state is CompositorWorkerState.Failed or CompositorWorkerState.DeviceLost)
                return "failed (" + state + ")";
            var beat = Volatile.Read(ref Shared.Control.Heartbeat);
            if (beat != _lastBeat || state != CompositorWorkerState.Ready)
                (_lastBeat, _beatSince) = (beat, Stopwatch.GetTimestamp());
            else if (Stopwatch.GetElapsedTime(_beatSince).TotalSeconds > StallSeconds)
                return "stopped answering";
            return null;
        }

        /// <summary>
        /// True when the producer exited due to a TrackDecode cross-adapter heap/sharing refusal (e.g. <c>0x80070057</c> or non-DeviceLost
        /// heap refusal), so only <see cref="GpuWorkload.TrackDecode"/> latches off instead of disabling the entire card for strips/AI.
        /// </summary>
        public bool IsCrossAdapterRefusal(string why)
        {
            var state = (CompositorWorkerState)Volatile.Read(ref Shared.Control.WorkerState);
            if (state == CompositorWorkerState.DeviceLost || (Process.HasExited && Process.ExitCode == CompositorProtocol.DeviceLostExitCode))
                return false;
            var lastError = Volatile.Read(ref Shared.Control.LastError);
            if (lastError == unchecked((int)0x80070057))
                return true;
            var note = CompositorSharedMemory.ReadString(Shared.Control.Message);
            return MultiGpuFaults.IsCrossAdapterRefusal(note) || MultiGpuFaults.IsCrossAdapterRefusal(why);
        }

        /// <summary>Asks the producer to end, then ends it (it holds no state worth keeping; the primary keeps its quarantined objects).</summary>
        public void End()
        {
            if (Process.HasExited)
                return;
            Volatile.Write(ref Shared.Control.Command, (int)CompositorCommand.Shutdown);
            Wake.Set();
            if (!Process.WaitForExit(500))
                Process.Kill();
        }

        public void Dispose()
        {
            Process.Dispose();
            Wake.Dispose();
            Shared.Dispose();
        }
    }
}
