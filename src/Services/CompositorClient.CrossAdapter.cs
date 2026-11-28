using System.Diagnostics;
using System.Globalization;
using HandPegApp.Compositor;

namespace HandPegApp.Services;

// ----- Pass 6.0B2 (A1-1): the isolated Track 2+ decode worker beside the player's -----
//
// With Track 2+ decode offloaded (CompositorMultiGpu: an unfaulted secondary GPU owns it), the player's client starts the producer worker on
// that card (CompositorWorker --cross-adapter, lane 0) with a control plane of its own, mirrors the player's source table into it and, with
// every published scene, the visible media layers above the bottom one (Track 2+; the bottom video stays the primary's own), and supervises
// it every supervisor turn: once it exits, fails or stops beating, its card is latched off for the session (MultiGpuFaults, no restart) and
// the player's worker stops taking part (its decode bit cleared). The primary's inbox latches the lane off on its own as well
// (CompositorWorker.CrossAdapter.cs) and decodes Track 2+ itself, as it does whenever no frame was handed across.

public sealed partial class CompositorClient
{
    /// <summary>Test seam: the producer's arguments for (its own base name, the player's base name) instead of the Multi-GPU policy's.</summary>
    internal static Func<string, string, IReadOnlyList<string>?>? CrossAdapterForTests { get; set; }

    // Volatile: the supervisor retires it while the pump mirrors into it (a retired producer's mapping stays until Close).
    private volatile CrossAdapterProducer? _producer;
    private CrossAdapterProducer? _retiredProducer;

    /// <summary>The running Track 2+ decode worker's process id (0: none).</summary>
    internal int CrossAdapterProcessId => _producer?.Process.ProcessId ?? 0;

    // Constructor, after CompositorMultiGpu.Apply (or with the test seam): the producer starts when the player's worker was given the decode
    // bit; a producer that cannot start clears the bit, so the primary never polls for a ring nobody makes.
    private void StartCrossAdapter()
    {
        ref var control = ref _shared.Control;
        if (CrossAdapterForTests is not null)
            _ = Interlocked.Or(ref MultiGpuControl.Int(ref control, MultiGpuControl.MultiGpuEnable), (int)MultiGpuEnableBits.CrossAdapterDecode);
        if ((MultiGpuControl.Enabled(ref control) & MultiGpuEnableBits.CrossAdapterDecode) == 0)
            return;
        var own = BaseName + ".xa0";
        var arguments = CrossAdapterForTests is { } forced ? forced(own, BaseName) : CompositorMultiGpu.CrossAdapterArguments(own, BaseName, 0);
        _producer = arguments is null ? null : CrossAdapterProducer.Start(own, string.Join(' ', arguments) + FfmpegArguments());
        if (_producer is null)
            StopTakingPart();
    }

    // The player's worker stops adopting (and polling for) handed-across frames.
    private void StopTakingPart() =>
        _ = Interlocked.And(ref MultiGpuControl.Int(ref _shared.Control, MultiGpuControl.MultiGpuEnable), ~(int)MultiGpuEnableBits.CrossAdapterDecode);

    // Supervisor turn: a producer that is gone latches its card off for the session (it is never started again) and the player stops taking part.
    private void SuperviseCrossAdapter()
    {
        if (_producer is not { } producer || producer.Gone() is not { } why)
            return;
        var luid = Volatile.Read(ref producer.Shared.Control.AdapterLuid);
        if (luid == 0)
            luid = GpuAdapters.OwnerOf(GpuWorkload.TrackDecode).Luid;
        _ = MultiGpuFaults.Latch(luid, "the Track 2+ decode worker " + why);
        _producer = null;
        StopTakingPart();
        producer.End();
        lock (_gate)
            _retiredProducer = producer;
        AppLog.Write("Compositor: the Track 2+ decode worker " + why + "; Track 2+ decodes on the Compositor GPU for this session.");
    }

    // Close: the producer ends (asked, then killed); its mapping goes only when the caller's threads are done with it.
    private void CloseCrossAdapter(bool keepMemory)
    {
        foreach (var producer in new[] { _producer, _retiredProducer })
        {
            producer?.End();
            if (!keepMemory)
                producer?.Dispose();
        }

        (_producer, _retiredProducer) = (null, null);
    }

    /// <summary>The producer worker's control plane, its wake event and its process.</summary>
    private sealed class CrossAdapterProducer : IDisposable
    {
        /// <summary>A producer whose heartbeat stands still this long while ready is taken as hung (its decode lanes stop it, F11).</summary>
        private const double StallSeconds = 10;

        private readonly int[] _generations = new int[CompositorProtocol.MaxSources];
        private long _sequence, _lastBeat = -1, _beatSince = Stopwatch.GetTimestamp();
        private int _lastMirrored = -1;

        private CrossAdapterProducer(CompositorSharedMemory shared, EventWaitHandle wake, WorkerProcess process) => (Shared, Wake, Process) = (shared, wake, process);

        public CompositorSharedMemory Shared { get; }

        public EventWaitHandle Wake { get; }

        public WorkerProcess Process { get; }

        public static CrossAdapterProducer? Start(string baseName, string arguments)
        {
            CompositorSharedMemory? shared = null;
            EventWaitHandle? wake = null;
            try
            {
                shared = CompositorSharedMemory.Create(baseName);
                wake = new EventWaitHandle(false, EventResetMode.AutoReset, CompositorProtocol.WakeEvent(baseName));
                var process = WorkerProcess.Start(arguments, readOutput: false);
                AppLog.Write(string.Create(CultureInfo.InvariantCulture, $"Compositor: the Track 2+ decode worker started (process {process.ProcessId})."));
                return new CrossAdapterProducer(shared, wake, process);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                AppLog.Write("Compositor: the Track 2+ decode worker could not start", ex);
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
        /// Publishes the player's scene (in <paramref name="player"/>'s writer slot) to the producer with only its visible media layers above
        /// the bottom one, and wakes it; a scene with none after one with none is not sent again.
        /// </summary>
        public void Mirror(CompositorSharedMemory player)
        {
            var from = player.WriterSlot;
            ref var header = ref player.SceneHeader(from);
            var to = Shared.WriterSlot;
            var count = Math.Clamp(header.ActiveLayerCount, 0, CompositorProtocol.MaxLayers);
            var (kept, bottom) = (0, true);
            for (var i = 0; i < count; i++)
            {
                ref var layer = ref player.Layer(from, i);
                if (layer.SourceKind != (int)GpuSourceKind.Media || (layer.Flags & GpuLayerDescriptor.FlagVisible) == 0)
                    continue;
                if (bottom)
                {
                    bottom = false; // Track 1: the primary's own decode
                    continue;
                }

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
