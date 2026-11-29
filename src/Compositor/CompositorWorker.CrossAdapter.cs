using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;
using Microsoft.Win32.SafeHandles;
using static HandPegApp.Native.Kernel32;

namespace HandPegApp.Compositor;

// ----- Pass 6.0B2 (a): Track 2+ decode on a secondary GPU, handed across into the primary FrameCache (the CompositorWorker.Turbo.cs seams) -----
//
// The secondary worker is a compositor worker of its own (its own control plane, made by the editor as for a strip worker, carrying the
// scene's Track 2+ layers) on the secondary adapter, run with --cross-adapter <primary base> <lane>. It decodes with its own DecoderPool and,
// instead of compositing, copies each exact frame into its lane's ring: one shared cross-adapter buffer per slot (D3D12 never shares planar
// NV12 across adapters), a shared fence it signals after each copy, and the slot published (CrossAdapterSlots: seqlock, frame numbers,
// acknowledgements) with its CrossAdapterFrameInfo. The primary adopts a slot in order only once the CPU sees the fence past its copy (no
// primary queue ever waits a cross-adapter fence), copies it into a local frame on its own copy queue (FrameCache.AdoptCrossAdapter) and
// acknowledges it once that copy landed. A secondary fault (TDR, removal, a stopped heartbeat, its exit) never reaches the primary: the lane
// is latched off for the session (MultiGpuFaults; its shared objects quarantined, never freed under a copy) and Track 2+ decodes locally.

/// <summary>The ring section (CrossAdapterContract.RingName): a header, every lane's slots, then each slot's frame info.</summary>
internal static class CrossAdapterRing
{
    public const int Magic = 0x41435048, HeaderBytes = 128;

    /// <summary>
    /// Header words: int magic, int CrossAdapterMode, int active-lane bitmap (each producer ors its bit in once its lane is whole), then one
    /// record per lane (F5: concurrent producers never share a LUID, process, heartbeat or fault word).
    /// </summary>
    public const int MagicAt = 0, ModeAt = 4, ActiveLanesAt = 8, LanesAt = 16, LaneBytes = 32;

    /// <summary>A lane record's words: long LUID, int producer process, int generation, long heartbeat, int broken.</summary>
    public const int LaneLuid = 0, LaneProducer = 8, LaneGeneration = 12, LaneHeartbeat = 16, LaneBroken = 24;

    /// <summary>The offset of lane <paramref name="lane"/>'s record.</summary>
    public static int LaneAt(int lane) => LanesAt + lane * LaneBytes;

    /// <summary>The largest frame a slot carries (UHD; P010 at two bytes a sample); larger ones decode on the primary.</summary>
    public const int MaxWidth = 3840, MaxHeight = 2160;

    public static readonly ulong SlotBytes = (ulong)CrossAdapterContract.Nv12(MaxWidth * 2, MaxHeight).TotalBytes;

    public static int SlotAt(int lane, int slot) => HeaderBytes + (lane * CrossAdapterContract.Slots + slot) * CrossAdapterSlot.Bytes;

    public static int InfoAt(int lane, int slot) => SlotAt(CrossAdapterContract.MaxLanes, 0) + (lane * CrossAdapterContract.Slots + slot) * CrossAdapterFrameInfo.Bytes;

    public static int Bytes => InfoAt(CrossAdapterContract.MaxLanes, 0);
}

public static unsafe partial class CompositorWorker
{
    /// <summary>A producer heartbeat older than this with copies outstanding latches the lane off (the primary never waits longer), ms.</summary>
    internal const int CrossAdapterStallMs = 2000;

    // ----- The secondary worker (producer) -----

    static partial void RunCrossAdapterDecode(string[] args, ref int exitCode)
    {
        _ = SetErrorMode(0x0001 | 0x0002);
        var at = Array.IndexOf(args, CrossAdapterOption);
        var primary = OptionValue(args, CrossAdapterOption);
        if (at < 0 || at + 2 >= args.Length || primary.Length == 0 || !int.TryParse(args[at + 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var lane)
            || lane is < 0 or >= CrossAdapterContract.MaxLanes)
            return;
        var adapter = int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) ? index : -1;
        FfmpegVideoDecoder.FfmpegPath = OptionValue(args, FfmpegOption);
        FfmpegVideoDecoder.FfprobePath = OptionValue(args, FfprobeOption);
        using var shared = CompositorSharedMemory.Open(args[1]);
        if (shared is null)
            return;
        using var client = OpenProcess(Synchronize, false, shared.Control.ClientPid);
        if (client.IsInvalid)
        {
            exitCode = 0;
            return;
        }

        using var clientExit = new ProcessHandleWait(client);
        var code = 0;
        var thread = new Thread(() => code = CrossAdapterWork(shared, adapter, primary, lane, clientExit)) { Name = "Cross-adapter decode", IsBackground = false };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();
        exitCode = code;
    }

    private static int CrossAdapterWork(CompositorSharedMemory shared, int adapter, string primary, int lane, WaitHandle clientExit)
    {
        ref var control = ref shared.Control;
        control.WorkerPid = Environment.ProcessId;
        NextGenControl.ResetWorkerWords(ref control);
        MultiGpuControl.ResetWorkerWords(ref control);
        Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.WorkerRoleWord), (int)CompositorWorkerRole.CrossAdapterDecode);
        Volatile.Write(ref control.WorkerState, (int)CompositorWorkerState.Starting);
        GpuDevice? gpu = null;
        DecoderPool? decoders = null;
        CrossAdapterOutbox? outbox = null;
        try
        {
            _ = Com.CoInitializeEx(0, Com.CoInitMultithreaded);
            using var wake = EventWaitHandle.OpenExisting(CompositorProtocol.WakeEvent(shared.BaseName));
            gpu = GpuDevice.Create(adapter);
            var device = gpu.D3D12 ?? throw new GpuException(Com.Unsupported, "Cross-adapter decode needs a Direct3D 12 device");
            GpuNativeBreadcrumbs.Adapter = gpu.AdapterLuid;
            ApplyDecodeLanes(ref control, gpu); // F17: the secondary's decoders pick their queues by the override too
            decoders = new DecoderPool(gpu, shared);
            outbox = CrossAdapterOutbox.Create(device, primary, lane);
            (control.AdapterLuid, control.AdapterIndex, control.UnifiedMemory) = (gpu.AdapterLuid, gpu.AdapterIndex, gpu.UnifiedMemory ? 1 : 0);
            Volatile.Write(ref MultiGpuControl.Long(ref control, MultiGpuControl.SecondaryLuid), gpu.AdapterLuid);
            Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.CrossAdapterModeWord), (int)CrossAdapterMode.SharedBuffer);
            Note(shared, $"{gpu.AdapterName}: Track 2+ decode for lane {lane}");
            Volatile.Write(ref control.WorkerState, (int)CompositorWorkerState.Ready);
            WaitHandle[] waits = [wake, clientExit, decoders.FramesArrived];
            while (true)
            {
                // F11: a decode lane stuck in one call stops both beats, the editor's control heartbeat and the lane heartbeat the primary
                // watches (its stall latches the lane off), so a hung decoder never looks healthy while this thread keeps polling.
                var stuck = decoders.LaneStuckFor(8);
                if (!stuck)
                    Interlocked.Increment(ref control.Heartbeat);
                if (decoders.LaneFault is { } fault)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(fault);
                if ((CompositorCommand)Interlocked.Exchange(ref control.Command, 0) == CompositorCommand.Shutdown)
                {
                    Volatile.Write(ref control.WorkerState, (int)CompositorWorkerState.Exiting);
                    return 0;
                }

                decoders.TakeHints();
                decoders.Tidy();
                var slot = shared.TakeLatest(out _);
                ref var header = ref shared.SceneHeader(slot);
                var count = Math.Clamp(header.ActiveLayerCount, 0, CompositorProtocol.MaxLayers);
                for (var i = 0; i < count; i++)
                {
                    ref var layer = ref shared.Layer(slot, i);
                    if (layer.SourceKind == (int)GpuSourceKind.Media && (layer.Flags & GpuLayerDescriptor.FlagVisible) != 0
                        && decoders.Request(layer.SourceId, layer.MediaSeconds, layer.SourcePathHash, layer.ClipKey))
                        outbox.Offer(decoders, layer.SourceId, layer.SourcePathHash, layer.MediaSeconds);
                }

                if (!stuck)
                    outbox.Beat();
                Volatile.Write(ref MultiGpuControl.Long(ref control, MultiGpuControl.CrossAdapterFrames), outbox.Published);
                gpu.CheckAlive();
                if (WaitHandle.WaitAny(waits, 4) == 1)
                    return 0;
            }
        }
        catch (GpuException ex) when (ex.IsDeviceLost)
        {
            control.LastError = ex.Code;
            AppLog.Write("Cross-adapter decode worker: device lost", ex);
            Note(shared, FaultLine(ex));
            outbox?.Break();
            Volatile.Write(ref control.WorkerState, (int)CompositorWorkerState.DeviceLost);
            return CompositorProtocol.DeviceLostExitCode;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            control.LastError = ex is GpuException gpuFault ? gpuFault.Code : ex.HResult;
            AppLog.Write("Cross-adapter decode worker failed", ex);
            Note(shared, FaultLine(ex));
            outbox?.Break();
            Volatile.Write(ref control.WorkerState, (int)CompositorWorkerState.Failed);
            return 1;
        }
        finally
        {
            // F2: a copy-out that timed out may still run on the uploader's private queue, which the device's WaitIdle does not cover: its
            // source frame stays pinned and nothing it reads or writes (frames, shared buffers, heaps, the uploader) is freed unless the
            // device is confirmed removed; the process's exit reclaims them.
            var copyStuck = outbox is { CopyInFlight: true } && gpu?.D3D12 is { } stuck && stuck.CaptureRemoval() >= 0;
            if (!copyStuck)
            {
                // A device that does not go idle keeps the ring (never freed under the copy queue); the process's exit releases it.
                if (gpu?.D3D12 is not { } d3d12 || d3d12.WaitIdle(2000) || d3d12.CaptureRemoval() < 0)
                    outbox?.Dispose();
                decoders?.Dispose();
                if (gpu is not null && (decoders?.DisposedCleanly ?? true))
                {
                    GpuFrame.Release(gpu);
                    gpu.Dispose();
                }
            }
        }
    }

    /// <summary>The producer's lane: the ring section, one shared buffer per slot, the lane's shared fence and the copy queue that fills them.</summary>
    private sealed class CrossAdapterOutbox : IDisposable
    {
        private readonly MemoryMappedFile _mapping;
        private readonly MemoryMappedViewAccessor _view;
        private readonly byte* _base;
        private readonly int _lane;
        private readonly nint[] _heaps = new nint[CrossAdapterContract.Slots], _handles = new nint[CrossAdapterContract.Slots], _buffers = new nint[CrossAdapterContract.Slots];
        private readonly Dx12Fence _fence;
        private readonly nint _fenceHandle;
        private readonly FrameUploader _uploader;
        private readonly (int Serial, double Time)[] _recent = new (int, double)[16];
        private int _recentAt;
        private long _next = 1;
        private ulong _signalled;

        private CrossAdapterOutbox(MemoryMappedFile mapping, MemoryMappedViewAccessor view, int lane, Dx12Fence fence, nint fenceHandle, FrameUploader uploader)
        {
            (_mapping, _view, _lane, _fence, _fenceHandle, _uploader) = (mapping, view, lane, fence, fenceHandle, uploader);
            byte* at = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref at);
            _base = at + view.PointerOffset;
        }

        public long Published => _next - 1;

        /// <summary>F2: a copy-out timed out and may still run on the uploader's queue (its source stays pinned, nothing is freed).</summary>
        public bool CopyInFlight { get; private set; }

        private ref long LaneLong(int word) => ref *(long*)(_base + CrossAdapterRing.LaneAt(_lane) + word);

        private ref int LaneInt(int word) => ref *(int*)(_base + CrossAdapterRing.LaneAt(_lane) + word);

        public static CrossAdapterOutbox Create(Dx12Device device, string primary, int lane)
        {
            var mapping = MemoryMappedFile.CreateOrOpen(CrossAdapterContract.RingName(primary), CrossAdapterRing.Bytes);
            var (fence, fenceHandle) = device.CreateCrossAdapterFence(CrossAdapterContract.FenceName(primary, lane));
            var outbox = new CrossAdapterOutbox(mapping, mapping.CreateViewAccessor(0, CrossAdapterRing.Bytes), lane, fence, fenceHandle, new FrameUploader(device, "cross-adapter out " + lane));
            for (var slot = 0; slot < CrossAdapterContract.Slots; slot++)
            {
                (outbox._heaps[slot], outbox._handles[slot]) = device.CreateCrossAdapterHeap(CrossAdapterRing.SlotBytes, CrossAdapterContract.HeapName(primary, lane, slot));
                outbox._buffers[slot] = device.PlaceCrossAdapterBuffer(outbox._heaps[slot], 0, CrossAdapterRing.SlotBytes, "HandPeg cross-adapter slot " + slot);
                new Span<byte>(outbox._base + CrossAdapterRing.SlotAt(lane, slot), CrossAdapterSlot.Bytes).Clear();
            }

            // F5: this lane's own record (identity, a new generation, its heartbeat and fault word), then the header, then its active bit.
            Volatile.Write(ref outbox.LaneLong(CrossAdapterRing.LaneLuid), device.AdapterLuid);
            Volatile.Write(ref outbox.LaneInt(CrossAdapterRing.LaneProducer), Environment.ProcessId);
            Volatile.Write(ref outbox.LaneLong(CrossAdapterRing.LaneHeartbeat), 0);
            Volatile.Write(ref outbox.LaneInt(CrossAdapterRing.LaneBroken), 0);
            _ = Interlocked.Increment(ref outbox.LaneInt(CrossAdapterRing.LaneGeneration));
            Volatile.Write(ref *(int*)(outbox._base + CrossAdapterRing.ModeAt), (int)CrossAdapterMode.SharedBuffer);
            Volatile.Write(ref *(int*)(outbox._base + CrossAdapterRing.MagicAt), CrossAdapterRing.Magic);
            _ = Interlocked.Or(ref *(int*)(outbox._base + CrossAdapterRing.ActiveLanesAt), 1 << lane);
            return outbox;
        }

        /// <summary>Hands across the exact frame of (<paramref name="id"/>, <paramref name="seconds"/>) when its lane's next slot is free and it was not just sent.</summary>
        public void Offer(DecoderPool decoders, int id, long pathHash, double seconds)
        {
            var serial = decoders.SerialOf(id);
            if (serial <= 0 || Recent(serial, seconds))
                return;
            var s = (int)((_next - 1) % CrossAdapterContract.Slots);
            ref var slot = ref *(CrossAdapterSlot*)(_base + CrossAdapterRing.SlotAt(_lane, s));
            if (!CrossAdapterSlots.Free(ref slot) || decoders.Cache.Exact(serial, seconds) is not { } frame)
                return;
            var keepPinned = false;
            try
            {
                if (frame.Planar is not { } planar || frame.Width > CrossAdapterRing.MaxWidth || frame.Height > CrossAdapterRing.MaxHeight || !frame.WaitLanded(200))
                    return;
                var footprint = CrossAdapterContract.Nv12(frame.Width * (frame.TenBit ? 2 : 1), frame.Height);

                // The pin holds the frame only while this queue reads it (its texture is not on the cache's retirement stamps). F2 / F9: a copy
                // not seen done on its local fence (it timed out, or its submission or local signal failed, so it may still run) keeps its pin
                // and everything it touches on every exit path (CopyInFlight: the worker's teardown frees none of it unless the device is
                // confirmed removed); the shared signal's failure is raised only once the local copy is seen done.
                var landed = false;
                try
                {
                    var copied = _uploader.CopyToFootprint(planar, _buffers[s], 0, footprint.LumaPitch, (ulong)footprint.ChromaOffset, frame.TenBit, 0, 0, _fence,
                        ++_signalled, out var signal);
                    landed = _uploader.TryWaitFor(copied, 200);
                    if (!landed)
                        throw new GpuException(Com.DeviceHung, "The cross-adapter copy-out did not finish within 200 ms");
                    Com.Check(signal, "ID3D12CommandQueue::Signal (cross-adapter fence)");
                }
                finally
                {
                    if (!landed)
                        (keepPinned, CopyInFlight) = (true, true);
                }

                *(CrossAdapterFrameInfo*)(_base + CrossAdapterRing.InfoAt(_lane, s)) = new CrossAdapterFrameInfo
                {
                    Until = frame.Until,
                    ChromaOffset = (ulong)footprint.ChromaOffset,
                    Matrix = frame.Matrix,
                    Transfer = frame.Transfer,
                    Flags = (frame.TenBit ? CrossAdapterFrameInfo.FlagTenBit : 0) | (frame.FullRange ? CrossAdapterFrameInfo.FlagFullRange : 0)
                            | (frame.KeyFrame ? CrossAdapterFrameInfo.FlagKeyFrame : 0) | (frame.Closed ? CrossAdapterFrameInfo.FlagClosed : 0),
                };
                CrossAdapterSlots.Publish(ref slot, _next, id, pathHash, frame.Time, CrossAdapterMode.SharedBuffer, frame.Width, frame.Height, footprint.LumaPitch, _signalled);
                _next++;
                _recent[_recentAt++ % _recent.Length] = (serial, seconds);
            }
            finally
            {
                if (!keepPinned)
                    decoders.Cache.Unpin(frame);
            }
        }

        public void Beat() => Interlocked.Increment(ref LaneLong(CrossAdapterRing.LaneHeartbeat));

        /// <summary>The producer failed: the consumer latches this lane off at once instead of waiting out the stall.</summary>
        public void Break() => Volatile.Write(ref LaneInt(CrossAdapterRing.LaneBroken), 1);

        private bool Recent(int serial, double seconds)
        {
            foreach (var (s, t) in _recent)
            {
                if (s == serial && Math.Abs(t - seconds) < 1e-6)
                    return true;
            }

            return false;
        }

        public void Dispose()
        {
            for (var slot = 0; slot < CrossAdapterContract.Slots; slot++)
            {
                Com.Release(ref _buffers[slot]);
                Com.Release(ref _heaps[slot]);
                if (_handles[slot] != 0)
                    CloseHandle(_handles[slot]);
            }

            if (_fenceHandle != 0)
                CloseHandle(_fenceHandle);
            _uploader.Dispose();
            _fence.Dispose();
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
            _mapping.Dispose();
        }
    }

    // ----- The primary worker (consumer) -----

    // The inbox lives for the session: a lane latched off keeps its shared objects in it (quarantined: a hung secondary may still write them,
    // and nothing is freed under a copy) while the other lanes go on.
    private static CrossAdapterInbox? _inbox;
    private static long _inboxRetryAt;

    static partial void DrainCrossAdapter(CompositorSharedMemory shared, DecoderPool decoders, ref int arrived)
    {
        ref var control = ref shared.Control;
        var now = Environment.TickCount64;
        if (_inbox is null)
        {
            if (now < _inboxRetryAt || decoders.Cache.Device12 is not { } device)
                return;
            _inbox = CrossAdapterInbox.Open(device, shared.BaseName);
            if (_inbox is null)
            {
                _inboxRetryAt = now + 500;
                return;
            }

            Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.CrossAdapterModeWord), (int)CrossAdapterMode.SharedBuffer);
        }

        var inbox = _inbox;
        inbox.Drain(shared, decoders, now, ref arrived);
        Volatile.Write(ref MultiGpuControl.Long(ref control, MultiGpuControl.SecondaryLuid), inbox.SecondaryLuid);

        // F10: a secondary's fault stays its lane's own: that lane is latched off (its objects quarantined in the inbox, its Track 2+ frames
        // decoded here again) while every healthy lane keeps draining and being acknowledged.
        for (var i = 0; i < inbox.NewFaults.Count; i++)
        {
            var (luid, fault) = inbox.NewFaults[i];
            _ = MultiGpuFaults.Latch(luid, fault);
            Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.FallbackWord), (int)MultiGpuFallback.Faulted);
            Note(shared, "Track 2+ decode is back on this GPU: " + fault);
        }

        if (inbox.NewFaults.Count > 0 && !inbox.AnyLaneHealthy)
            Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.CrossAdapterModeWord), (int)CrossAdapterMode.None);

        Volatile.Write(ref MultiGpuControl.Long(ref control, MultiGpuControl.CrossAdapterFrames), inbox.Adopted);
        Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.CrossAdapterFallbacks), inbox.Dropped);
    }

    /// <summary>The consumer's view of the ring: the section, every slot's shared buffer and lane fence (opened by name), and what it acknowledges.</summary>
    private sealed class CrossAdapterInbox
    {
        private readonly MemoryMappedFile _mapping;
        private readonly MemoryMappedViewAccessor _view;
        private readonly byte* _base;
        private readonly Dx12Device _device;
        private readonly string _primary;
        // F1: each slot's opened heap is kept beside the buffer placed in it (a placed resource holds no reference to its heap): neither is
        // released while a local copy may read it (an inbox latched off keeps both in quarantine; the process's exit reclaims them).
        private readonly nint[,] _heaps = new nint[CrossAdapterContract.MaxLanes, CrossAdapterContract.Slots];
        private readonly nint[,] _buffers = new nint[CrossAdapterContract.MaxLanes, CrossAdapterContract.Slots];
        private readonly Dx12Fence?[] _fences = new Dx12Fence?[CrossAdapterContract.MaxLanes];
        private readonly long[] _expected = [1, 1, 1];
        private readonly Queue<(int Lane, int Slot, long Sequence, ulong Copied)> _unacknowledged = new();

        // F4 / F5: each lane's producer as first seen (its generation, its process watched for exit) and its own heartbeat.
        private readonly int[] _generation = new int[CrossAdapterContract.MaxLanes];
        private readonly SafeWaitHandle?[] _producerHandles = new SafeWaitHandle?[CrossAdapterContract.MaxLanes];
        private readonly ProcessHandleWait?[] _producers = new ProcessHandleWait?[CrossAdapterContract.MaxLanes];
        private readonly long[] _heartbeat = new long[CrossAdapterContract.MaxLanes], _heartbeatAt = new long[CrossAdapterContract.MaxLanes];

        // F3: a sharing failure of a slot's heap or buffer (this adapter pair cannot take the secondary's objects): the lane falls back.
        private string _fault = "";

        // F10: each lane's latched fault ("" while healthy; a faulted lane is never read again, its objects kept), and the faults this
        // drain found (lane LUID and reason), reused so a turn allocates nothing.
        private readonly string[] _latchedOff = ["", "", ""];
        private readonly List<(long Luid, string Reason)> _newFaults = new(CrossAdapterContract.MaxLanes);
        private int _activeLanes;

        private CrossAdapterInbox(MemoryMappedFile mapping, MemoryMappedViewAccessor view, Dx12Device device, string primary)
        {
            (_mapping, _view, _device, _primary) = (mapping, view, device, primary);
            byte* at = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref at);
            _base = at + view.PointerOffset;
        }

        /// <summary>The secondary LUID the readout shows: the first active lane's, and after a fault the faulting lane's (the one latched).</summary>
        public long SecondaryLuid { get; private set; }

        public long Adopted { get; private set; }

        public int Dropped { get; private set; }

        /// <summary>F10: the lanes the last <see cref="Drain"/> latched off (each lane's LUID and why); empty on a healthy turn.</summary>
        public IReadOnlyList<(long Luid, string Reason)> NewFaults => _newFaults;

        /// <summary>F10: some lane a producer made whole is not latched off (or none is whole yet).</summary>
        public bool AnyLaneHealthy
        {
            get
            {
                for (var lane = 0; lane < CrossAdapterContract.MaxLanes; lane++)
                {
                    if ((_activeLanes & (1 << lane)) != 0 && _latchedOff[lane].Length == 0)
                        return true;
                }

                return _activeLanes == 0;
            }
        }

        /// <summary>The ring a secondary worker made for <paramref name="primary"/>; null while it is not there (or not ready).</summary>
        public static CrossAdapterInbox? Open(Dx12Device device, string primary)
        {
            MemoryMappedFile mapping;
            try
            {
                mapping = MemoryMappedFile.OpenExisting(CrossAdapterContract.RingName(primary), MemoryMappedFileRights.ReadWrite);
            }
            catch (FileNotFoundException)
            {
                return null;
            }

            var view = mapping.CreateViewAccessor(0, CrossAdapterRing.Bytes);
            var inbox = new CrossAdapterInbox(mapping, view, device, primary);
            if (Volatile.Read(ref *(int*)(inbox._base + CrossAdapterRing.MagicAt)) == CrossAdapterRing.Magic)
                return inbox;
            inbox.Close();
            return null;
        }

        /// <summary>
        /// Adopts every whole slot in order whose copy the CPU sees done; acknowledges each once its local copy landed. F10: a lane that
        /// faults is latched off on its own (in <see cref="NewFaults"/>) and skipped from then on; the other lanes are drained as before.
        /// </summary>
        public void Drain(CompositorSharedMemory shared, DecoderPool decoders, long now, ref int arrived)
        {
            _newFaults.Clear();

            // F5: the lanes some producer made whole (an atomic bitmap), each with its own identity, heartbeat and fault word.
            var active = _activeLanes = Volatile.Read(ref *(int*)(_base + CrossAdapterRing.ActiveLanesAt));
            for (var lane = 0; lane < CrossAdapterContract.MaxLanes; lane++)
            {
                if ((active & (1 << lane)) == 0 || _latchedOff[lane].Length > 0)
                    continue;
                var record = _base + CrossAdapterRing.LaneAt(lane);
                var luid = Volatile.Read(ref *(long*)(record + CrossAdapterRing.LaneLuid));
                if (SecondaryLuid == 0)
                    SecondaryLuid = luid;
                if (LaneFault(lane, record, now) is { Length: > 0 } laneFault)
                {
                    Faulted(lane, luid, laneFault);
                    continue;
                }

                if ((_fences[lane] ??= _device.OpenCrossAdapterFence(CrossAdapterContract.FenceName(_primary, lane))) is not { } fence)
                {
                    Faulted(lane, luid, "this adapter pair shares no cross-adapter fence");
                    continue;
                }

                var completed = fence.Fence.CompletedValue;
                if (completed == ulong.MaxValue)
                {
                    Faulted(lane, luid, "the secondary GPU was removed");
                    continue;
                }

                for (var taken = 0; taken < CrossAdapterContract.Slots; taken++)
                {
                    var n = _expected[lane];
                    var s = (int)((n - 1) % CrossAdapterContract.Slots);
                    ref var slot = ref *(CrossAdapterSlot*)(_base + CrossAdapterRing.SlotAt(lane, s));
                    var (id, hash) = (Volatile.Read(ref slot.SourceId), Volatile.Read(ref slot.SourcePathHash));
                    if (!CrossAdapterSlots.TryRead(ref slot, n, id, hash, out var frame))
                        break;
                    if (frame.FenceValue > completed)
                        break; // its copy still runs on the secondary: CPU-checked again next turn, never GPU-waited here

                    // F4: the primary's own source table must still name the file the secondary decoded for that id.
                    var current = id is >= 0 and < CompositorProtocol.MaxSources ? Volatile.Read(ref shared.Source(id).PathHash) : 0;
                    var serial = current != 0 && current == frame.SourcePathHash ? decoders.SerialOf(id) : 0;
                    var info = *(CrossAdapterFrameInfo*)(_base + CrossAdapterRing.InfoAt(lane, s));
                    ulong copied = 0;
                    if (serial > 0 && Buffer(lane, s) is var buffer and not 0 && decoders.Cache.AdoptCrossAdapter(serial, buffer, frame, info, out copied) is not null)
                    {
                        Adopted++;
                        arrived++;
                    }
                    else
                    {
                        Dropped++;
                    }

                    _unacknowledged.Enqueue((lane, s, frame.Sequence, copied));
                    _expected[lane] = n + 1;
                    if (_fault.Length > 0)
                        break; // F3: this pair cannot take the lane's objects: no further slot of it is tried
                }

                if (_fault.Length > 0)
                {
                    Faulted(lane, luid, _fault);
                    _fault = "";
                }
            }

            // A slot goes back to its producer only once the local copy out of its shared buffer landed (copies land in order).
            while (_unacknowledged.TryPeek(out var pending) && decoders.Cache.CrossAdapterCopied(pending.Copied))
            {
                _ = _unacknowledged.Dequeue();
                CrossAdapterSlots.Acknowledge(ref *(CrossAdapterSlot*)(_base + CrossAdapterRing.SlotAt(pending.Lane, pending.Slot)), pending.Sequence);
            }
        }

        // F10: the faulting lane alone is latched off (its LUID shown and given to MultiGpuFaults; its objects stay in this inbox).
        private void Faulted(int lane, long luid, string reason)
        {
            SecondaryLuid = luid;
            _latchedOff[lane] = reason;
            _newFaults.Add((luid, reason));
        }

        /// <summary>
        /// F4 / F5: a lane's producer failed, restarted, exited or stopped beating for <see cref="CrossAdapterStallMs"/> (whether or not one of
        /// its slots is outstanding: one killed before its first slot, or between frames, is caught too); "" while it is alive.
        /// </summary>
        private string LaneFault(int lane, byte* record, long now)
        {
            if (Volatile.Read(ref *(int*)(record + CrossAdapterRing.LaneBroken)) != 0)
                return "the secondary decode worker failed";
            var generation = Volatile.Read(ref *(int*)(record + CrossAdapterRing.LaneGeneration));
            if (_generation[lane] == 0)
            {
                var process = OpenProcess(Synchronize, false, Volatile.Read(ref *(int*)(record + CrossAdapterRing.LaneProducer)));
                if (process.IsInvalid)
                {
                    process.Dispose();
                    return "the secondary decode worker exited";
                }

                (_generation[lane], _producerHandles[lane], _producers[lane]) = (generation, process, new ProcessHandleWait(process));
                (_heartbeat[lane], _heartbeatAt[lane]) = (Volatile.Read(ref *(long*)(record + CrossAdapterRing.LaneHeartbeat)), now);
                _expected[lane] = Resync(lane);
            }
            else if (generation != _generation[lane])
            {
                return "the secondary decode worker restarted";
            }

            if (_producers[lane] is { } producer && producer.WaitOne(0))
                return "the secondary decode worker exited";
            var beat = Volatile.Read(ref *(long*)(record + CrossAdapterRing.LaneHeartbeat));
            if (beat != _heartbeat[lane])
                (_heartbeat[lane], _heartbeatAt[lane]) = (beat, now);
            else if (now - _heartbeatAt[lane] > CrossAdapterStallMs)
                return "the secondary decode worker stalled";
            return "";
        }

        // A1-1: the frame a lane seen for the first time hands over next. A primary worker started while its producer already runs (the
        // editor's recovery of the player) takes up the producer's numbering: the oldest whole slot not acknowledged, else the one after the
        // newest (1 for a new lane); each slot is read as the seqlock allows (a slot being written is skipped).
        private long Resync(int lane)
        {
            long oldest = long.MaxValue, newest = 0;
            for (var s = 0; s < CrossAdapterContract.Slots; s++)
            {
                ref var slot = ref *(CrossAdapterSlot*)(_base + CrossAdapterRing.SlotAt(lane, s));
                var sequence = Volatile.Read(ref slot.Sequence);
                if (sequence == 0 || (sequence & 1) != 0)
                    continue;
                var frame = Volatile.Read(ref slot.FrameNumber);
                var acknowledged = Volatile.Read(ref slot.Acknowledged) == unchecked((int)sequence);
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref slot.Sequence) != sequence)
                    continue;
                newest = Math.Max(newest, frame);
                if (!acknowledged)
                    oldest = Math.Min(oldest, frame);
            }

            return oldest != long.MaxValue ? oldest : newest + 1;
        }

        // The slot's shared buffer, opened on first use. F3: a heap this pair cannot open, or a buffer it cannot place, is a sharing fault
        // (the lane falls back to local decode) rather than frames dropped forever or an exception into the primary worker; only the
        // primary device's own loss propagates. F1: the heap is kept with its buffer.
        private nint Buffer(int lane, int slot)
        {
            if (_buffers[lane, slot] != 0)
                return _buffers[lane, slot];
            var heap = _device.OpenCrossAdapterHeap(CrossAdapterContract.HeapName(_primary, lane, slot));
            if (heap == 0)
            {
                _fault = "this adapter pair cannot open the secondary's cross-adapter heap";
                return 0;
            }

            try
            {
                _buffers[lane, slot] = _device.PlaceCrossAdapterBuffer(heap, 0, CrossAdapterRing.SlotBytes, "HandPeg cross-adapter intake " + slot);
                _heaps[lane, slot] = heap;
                return _buffers[lane, slot];
            }
            catch (GpuException ex) when (!ex.IsDeviceLost || _device.CaptureRemoval() >= 0)
            {
                AppLog.Write("Cross-adapter intake: the secondary's shared buffer cannot be placed", ex);
                Com.Release(ref heap);
                _fault = "the secondary's cross-adapter buffer cannot be placed here: " + ex.Message;
                return 0;
            }
        }

        private void Close()
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
            _mapping.Dispose();
        }
    }
}
