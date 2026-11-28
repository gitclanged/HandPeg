using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;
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
    public const int Magic = 0x41435048, HeaderBytes = 64;

    /// <summary>Header words: int magic, int CrossAdapterMode, long secondary LUID, int producer process, int lanes, long heartbeat, int broken.</summary>
    public const int MagicAt = 0, ModeAt = 4, LuidAt = 8, ProducerAt = 16, LanesAt = 20, HeartbeatAt = 24, BrokenAt = 32;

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
                if (!decoders.LaneStuckFor(8))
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
            // A device that does not go idle keeps the ring (never freed under the copy queue); the process's exit releases it.
            if (gpu?.D3D12 is not { } d3d12 || d3d12.WaitIdle(2000) || d3d12.CaptureRemoval() < 0)
                outbox?.Dispose();
            decoders?.Dispose();
            if (gpu is not null)
            {
                GpuFrame.Release(gpu);
                gpu.Dispose();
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

            Volatile.Write(ref *(int*)(outbox._base + CrossAdapterRing.ModeAt), (int)CrossAdapterMode.SharedBuffer);
            Volatile.Write(ref *(long*)(outbox._base + CrossAdapterRing.LuidAt), device.AdapterLuid);
            Volatile.Write(ref *(int*)(outbox._base + CrossAdapterRing.ProducerAt), Environment.ProcessId);
            Volatile.Write(ref *(int*)(outbox._base + CrossAdapterRing.BrokenAt), 0);
            var lanes = (int*)(outbox._base + CrossAdapterRing.LanesAt);
            Volatile.Write(ref *lanes, Math.Max(Volatile.Read(ref *lanes), lane + 1));
            Volatile.Write(ref *(int*)(outbox._base + CrossAdapterRing.MagicAt), CrossAdapterRing.Magic);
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
            try
            {
                if (frame.Planar is not { } planar || frame.Width > CrossAdapterRing.MaxWidth || frame.Height > CrossAdapterRing.MaxHeight || !frame.WaitLanded(200))
                    return;
                var footprint = CrossAdapterContract.Nv12(frame.Width * (frame.TenBit ? 2 : 1), frame.Height);
                var copied = _uploader.CopyToFootprint(planar, _buffers[s], 0, footprint.LumaPitch, (ulong)footprint.ChromaOffset, frame.TenBit, 0, 0, _fence, ++_signalled);

                // The pin holds the frame only while this queue reads it (its texture is not on the cache's retirement stamps).
                if (!_uploader.TryWaitFor(copied, 200))
                    throw new GpuException(Com.DeviceHung, "The cross-adapter copy-out did not finish within 200 ms");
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
                decoders.Cache.Unpin(frame);
            }
        }

        public void Beat() => Interlocked.Increment(ref *(long*)(_base + CrossAdapterRing.HeartbeatAt));

        /// <summary>The producer failed: the consumer latches the lane off at once instead of waiting out the stall.</summary>
        public void Break() => Volatile.Write(ref *(int*)(_base + CrossAdapterRing.BrokenAt), 1);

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

    private static CrossAdapterInbox? _inbox;
    private static long _inboxRetryAt;

    // Lanes latched off this session keep their shared objects (a hung secondary may still write them; never freed under a copy).
    private static readonly List<CrossAdapterInbox> _quarantined = [];

    static partial void DrainCrossAdapter(CompositorSharedMemory shared, DecoderPool decoders, ref int arrived)
    {
        ref var control = ref shared.Control;
        if (Volatile.Read(ref MultiGpuControl.Int(ref control, MultiGpuControl.FallbackWord)) == (int)MultiGpuFallback.Faulted)
            return;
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

            Volatile.Write(ref MultiGpuControl.Long(ref control, MultiGpuControl.SecondaryLuid), _inbox.SecondaryLuid);
            Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.CrossAdapterModeWord), (int)CrossAdapterMode.SharedBuffer);
        }

        var inbox = _inbox;
        if (inbox.Drain(shared, decoders, now, ref arrived) is { Length: > 0 } fault)
        {
            // The secondary's fault stays its own: latch the lane off, quarantine its objects, decode Track 2+ here again.
            _ = MultiGpuFaults.Latch(inbox.SecondaryLuid, fault);
            Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.FallbackWord), (int)MultiGpuFallback.Faulted);
            Volatile.Write(ref MultiGpuControl.Int(ref control, MultiGpuControl.CrossAdapterModeWord), (int)CrossAdapterMode.None);
            _quarantined.Add(inbox);
            _inbox = null;
            Note(shared, "Track 2+ decode is back on this GPU: " + fault);
        }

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
        private readonly nint[,] _buffers = new nint[CrossAdapterContract.MaxLanes, CrossAdapterContract.Slots];
        private readonly Dx12Fence?[] _fences = new Dx12Fence?[CrossAdapterContract.MaxLanes];
        private readonly long[] _expected = [1, 1, 1];
        private readonly Queue<(int Lane, int Slot, long Sequence, ulong Copied)> _unacknowledged = new();
        private long _heartbeat, _heartbeatAt;

        private CrossAdapterInbox(MemoryMappedFile mapping, MemoryMappedViewAccessor view, Dx12Device device, string primary)
        {
            (_mapping, _view, _device, _primary) = (mapping, view, device, primary);
            byte* at = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref at);
            _base = at + view.PointerOffset;
            SecondaryLuid = Volatile.Read(ref *(long*)(_base + CrossAdapterRing.LuidAt));
            (_heartbeat, _heartbeatAt) = (Volatile.Read(ref *(long*)(_base + CrossAdapterRing.HeartbeatAt)), Environment.TickCount64);
        }

        public long SecondaryLuid { get; }

        public long Adopted { get; private set; }

        public int Dropped { get; private set; }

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
            if (Volatile.Read(ref *(int*)(inbox._base + CrossAdapterRing.MagicAt)) == CrossAdapterRing.Magic && inbox.SecondaryLuid != 0 && inbox.SecondaryLuid != device.AdapterLuid)
                return inbox;
            inbox.Close();
            return null;
        }

        /// <summary>Adopts every whole slot in order whose copy the CPU sees done; acknowledges each once its local copy landed. A fault reason, or "".</summary>
        public string Drain(CompositorSharedMemory shared, DecoderPool decoders, long now, ref int arrived)
        {
            if (Volatile.Read(ref *(int*)(_base + CrossAdapterRing.BrokenAt)) != 0)
                return "the secondary decode worker failed";
            var lanes = Math.Clamp(Volatile.Read(ref *(int*)(_base + CrossAdapterRing.LanesAt)), 0, CrossAdapterContract.MaxLanes);
            var outstanding = false;
            for (var lane = 0; lane < lanes; lane++)
            {
                if ((_fences[lane] ??= _device.OpenCrossAdapterFence(CrossAdapterContract.FenceName(_primary, lane))) is not { } fence)
                    continue;
                var completed = fence.Fence.CompletedValue;
                if (completed == ulong.MaxValue)
                    return "the secondary GPU was removed";
                for (var taken = 0; taken < CrossAdapterContract.Slots; taken++)
                {
                    var n = _expected[lane];
                    var s = (int)((n - 1) % CrossAdapterContract.Slots);
                    ref var slot = ref *(CrossAdapterSlot*)(_base + CrossAdapterRing.SlotAt(lane, s));
                    var (id, hash) = (Volatile.Read(ref slot.SourceId), Volatile.Read(ref slot.SourcePathHash));
                    if (!CrossAdapterSlots.TryRead(ref slot, n, id, hash, out var frame))
                        break;
                    if (frame.FenceValue > completed)
                    {
                        outstanding = true; // its copy still runs on the secondary: CPU-checked again next turn, never GPU-waited here
                        break;
                    }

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
                }
            }

            // A slot goes back to its producer only once the local copy out of its shared buffer landed (copies land in order).
            while (_unacknowledged.TryPeek(out var pending) && decoders.Cache.CrossAdapterCopied(pending.Copied))
            {
                _ = _unacknowledged.Dequeue();
                CrossAdapterSlots.Acknowledge(ref *(CrossAdapterSlot*)(_base + CrossAdapterRing.SlotAt(pending.Lane, pending.Slot)), pending.Sequence);
            }

            var beat = Volatile.Read(ref *(long*)(_base + CrossAdapterRing.HeartbeatAt));
            if (beat != _heartbeat)
                (_heartbeat, _heartbeatAt) = (beat, now);
            else if (outstanding && now - _heartbeatAt > CrossAdapterStallMs)
                return "the secondary decode worker stalled";
            return "";
        }

        // The slot's shared buffer, opened on first use (0 while its heap cannot be opened).
        private nint Buffer(int lane, int slot)
        {
            if (_buffers[lane, slot] != 0)
                return _buffers[lane, slot];
            var heap = _device.OpenCrossAdapterHeap(CrossAdapterContract.HeapName(_primary, lane, slot));
            if (heap == 0)
                return 0;
            try
            {
                return _buffers[lane, slot] = _device.PlaceCrossAdapterBuffer(heap, 0, CrossAdapterRing.SlotBytes, "HandPeg cross-adapter intake " + slot);
            }
            finally
            {
                Com.Release(ref heap); // the placed buffer holds the heap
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
