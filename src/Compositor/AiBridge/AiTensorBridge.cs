using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.AiBridge;

// ----- The zero-copy AI bridge (Pass 6.0A; HandPeg.AiWorker.exe opens it from 6.0B: AiWorkerHost, tools\AiWorker) -----
//
// Compositor side (AiTensorBridge): the shared VRAM ring (Dx12SharedHeap, AiRingLayout, D3D12_HEAP_FLAG_SHARED) and two shared timeline
// fences (CreateSharedHandle by name). Pack converts a layer's NV12 / P010 / RGBA16F frame into the slot's NCHW FP16 input on the
// NORMAL-priority BackgroundCompute queue and signals AiInputFence with the frame number; Unpack, once AiOutputFence reached that number,
// has the same queue wait for it (GPU-side) and writes Depth / MotionVectors / AiMatte into layer textures. Nothing is copied between the
// processes and the preview's Graphics / Compute queues never wait on the AI. AI side (AiWorkerEndpoint): opens the ring and fences by name
// on the same adapter, waits for the input on its own queue, runs, signals the output. AiBridgeContract checks the handshake end to end.

/// <summary>The compositor's half of the zero-copy AI bridge.</summary>
internal sealed unsafe class AiTensorBridge : IDisposable
{
    private readonly Dx12Device _gpu;
    private readonly Dx12SharedHeap _heap;
    private readonly Dx12Fence _input, _output;
    private nint _inputHandle, _outputHandle;
    private readonly Dx12CommandList _list;
    private readonly nint[] _slots;
    private readonly uint[] _slotUavs;

    // The frame each slot last took (0: none yet): a slot is packed again only once the AI finished that frame.
    private readonly ulong[] _slotFrames;

    // F37 (Pass 6.0B2): the same frames, published to the AI side (AiSlotStamps).
    private readonly AiSlotStamps _stamps;

    private AiTensorBridge(Dx12Device gpu, AiRingLayout layout, Dx12SharedHeap heap, Dx12Fence input, Dx12Fence output, Dx12CommandList list, AiSlotStamps stamps)
    {
        (_gpu, Layout, _heap, _input, _output, _list, _stamps) = (gpu, layout, heap, input, output, list, stamps);
        _slots = new nint[CompositorProtocol.AiRingSlots];
        _slotUavs = new uint[CompositorProtocol.AiRingSlots];
        _slotFrames = new ulong[CompositorProtocol.AiRingSlots];
    }

    public AiRingLayout Layout { get; }

    /// <summary>Names the AI worker opens (the heap and both fences, by base name and generation).</summary>
    public string HeapName { get; private init; } = "";

    public string InputFenceName { get; private init; } = "";

    public string OutputFenceName { get; private init; } = "";

    /// <summary>Last frame number packed (signalled on the input fence) and the last the AI finished (output fence).</summary>
    public ulong Packed { get; private set; }

    public ulong Finished => _output.Completed is var done and not ulong.MaxValue ? done : 0;

    /// <summary>Why the bridge cannot run on this device (no bindless heap: Shader Model 6.6 and resource binding tier 3), else null.</summary>
    public static string? Unavailable(Dx12Device gpu) => gpu.Capabilities.Bindless ? null : "the AI bridge needs bindless resources (Shader Model 6.6)";

    /// <summary>Makes the ring and fences on the compositor's adapter under the protocol names of <paramref name="baseName"/>.</summary>
    public static AiTensorBridge Create(Dx12Device gpu, string baseName, int generation, AiRingLayout? layout = null)
    {
        if (Unavailable(gpu) is { } why)
            throw new GpuException(Com.Unsupported, why);
        var ring = layout ?? AiRingLayout.Default;
        var heapName = CompositorProtocol.AiRingHeap(baseName, generation);

        // F37: the slot stamps exist before the heap is named, so every ring the AI side opens has them.
        var stamps = AiSlotStamps.Create(heapName);
        Dx12SharedHeap heap;
        try
        {
            heap = Dx12SharedHeap.Create(gpu, ring.HeapBytes, heapName);
        }
        catch
        {
            stamps.Dispose();
            throw;
        }

        Dx12Fence? input = null, output = null;
        Dx12CommandList? list = null;
        try
        {
            input = Dx12Fence.Create(gpu.Device, shared: true);
            output = Dx12Fence.Create(gpu.Device, shared: true);
            list = Dx12CommandList.Create(gpu, gpu.BackgroundCompute, "AI bridge");
            var bridge = new AiTensorBridge(gpu, ring, heap, input, output, list, stamps)
            {
                HeapName = heapName,
                InputFenceName = CompositorProtocol.AiInputFence(baseName, generation),
                OutputFenceName = CompositorProtocol.AiOutputFence(baseName, generation),
            };
            bridge._inputHandle = input.Share(gpu.Device, bridge.InputFenceName);
            bridge._outputHandle = output.Share(gpu.Device, bridge.OutputFenceName);
            bridge.PlaceSlots();
            return bridge;
        }
        catch
        {
            list?.Dispose();
            output?.Dispose();
            input?.Dispose();
            heap.Dispose();
            stamps.Dispose();
            throw;
        }
    }

    private void PlaceSlots()
    {
        for (var slot = 0; slot < _slots.Length; slot++)
            (_slots[slot], _slotUavs[slot]) = PlaceSlot(_gpu, _heap, Layout, slot);
    }

    /// <summary>A slot's buffer placed in <paramref name="heap"/> and its raw (RWByteAddressBuffer) bindless UAV.</summary>
    internal static (nint Buffer, uint Uav) PlaceSlot(Dx12Device gpu, Dx12SharedHeap heap, AiRingLayout layout, int slot)
    {
        var buffer = heap.PlaceBuffer(layout.InputOffset(slot), layout.SlotBytes, "HandPeg AI slot " + slot);
        var uav = gpu.Descriptors.AllocatePersistent();
        var desc = new UnorderedAccessViewDesc12
        {
            Format = Dxgi12Format.R32Typeless,
            ViewDimension = D3D12.UavDimensionBuffer,
            BufferNumElements = (uint)(layout.SlotBytes / 4),
            BufferFlags = D3D12.BufferUavFlagRaw,
        };
        gpu.Device.CreateUnorderedAccessView(buffer, 0, &desc, gpu.Descriptors.Cpu(uav));
        return (buffer, uav);
    }

    /// <summary>The slot of <paramref name="frame"/>'s buffer (contract test reads it back) and its byte offsets of Depth, MotionVectors, AiMatte.</summary>
    internal nint SlotBuffer(ulong frame) => _slots[AiRingLayout.SlotOf(frame)];

    internal (uint Depth, uint Motion, uint Matte) PartOffsets(int slot) =>
        ((uint)(Layout.DepthOffset(slot) - Layout.InputOffset(slot)), (uint)(Layout.MotionVectorOffset(slot) - Layout.InputOffset(slot)),
            (uint)(Layout.MatteOffset(slot) - Layout.InputOffset(slot)));

    /// <summary>
    /// Packs a frame into slot <c>frame % slots</c> as NCHW FP16 (resampled to the inference size) and signals the input fence with
    /// <paramref name="frame"/> (> every earlier one) after it, all on BackgroundCompute. <paramref name="chromaSrv"/> 0: an RGBA16F
    /// frame (linear light, encoded to display gamma); else an NV12 / P010 frame with its matrix (1 BT.709, 2 BT.601, 4 BT.2020) and range.
    /// Returns false while the AI has not finished the frame that last used the slot (the ring is full: the frame is skipped, never waited for).
    /// Frame numbers may skip (a scrub packs every few frames), so the slot's own last frame decides, never <c>frame - slots</c>: frames 1
    /// and 1 + slots share a slot even when nothing was packed between them (Pass 6.0A3 L2).
    /// </summary>
    public bool Pack(ulong frame, uint lumaSrv, uint chromaSrv, int matrix = 1, bool fullRange = false)
    {
        if (frame <= Packed)
            throw new ArgumentOutOfRangeException(nameof(frame), "Frame numbers grow: the fences are timelines.");
        var slot = AiRingLayout.SlotOf(frame);
        if (_slotFrames[slot] != 0 && Finished < _slotFrames[slot])
            return false;
        var flags = (chromaSrv != 0 ? 1u : 0) | (matrix == 2 ? 2u : 0) | (fullRange ? 4u : 0) | (matrix == 4 ? 8u : 0);

        // F37: the slot's new frame is published before the slot is written, so the AI side never takes these contents for another frame.
        _stamps.Publish(slot, frame);
        try
        {
            _list.Begin();
            var indices = stackalloc uint[(int)Dx12RootSignatures.DrawIndexCount];
            (indices[0], indices[1], indices[2]) = (lumaSrv, _slotUavs[slot], chromaSrv);
            (indices[4], indices[5], indices[6]) = ((uint)Layout.Width, (uint)Layout.Height, flags);
            Dispatch("CSAiPack", indices, (Layout.Width / 2 + 7) / 8, (Layout.Height + 7) / 8);
            _list.Submit();
            Signal(_gpu.BackgroundCompute, _input, frame);
        }
        catch
        {
            _stamps.Publish(slot, 0); // a pack that failed part-way leaves the slot holding no frame
            throw;
        }

        Packed = frame;
        _slotFrames[slot] = frame;
        return true;
    }

    /// <summary>
    /// Writes the AI's results for <paramref name="frame"/> into layer textures (RGBA16F with UAVs, inference size): Depth into
    /// <paramref name="depth"/>.r, MotionVectors into <paramref name="motion"/>.rg, AiMatte into <paramref name="matte"/>.r (null skips one).
    /// False, recording nothing, until the AI signalled the frame: the caller keeps the layer's null views (the preview never waits).
    /// Also false when the frame never took its slot (skipped or refused) or a later frame took it since: the slot's own last frame
    /// decides, because the output fence is cumulative and frame numbers skip (Pass 6.0A3 L2).
    /// </summary>
    public bool Unpack(ulong frame, Dx12Texture? depth, Dx12Texture? motion, Dx12Texture? matte)
    {
        var slot = AiRingLayout.SlotOf(frame);

        // F7: the output fence is cumulative (a later frame's signal passes this one), so the slot's outputs must also be this frame's own.
        if (frame == 0 || _slotFrames[slot] != frame || Finished < frame || _stamps.OutputFrame(slot) != frame)
            return false;
        var (depthAt, motionAt, matteAt) = PartOffsets(slot);
        _gpu.BackgroundCompute.GpuWait(_output, frame);
        _list.Begin();
        var indices = stackalloc uint[(int)Dx12RootSignatures.DrawIndexCount];
        foreach (var (texture, offset, planes) in (ReadOnlySpan<(Dx12Texture?, uint, uint)>)[(depth, depthAt, 1u), (motion, motionAt, 2u), (matte, matteAt, 1u)])
        {
            if (texture is null)
                continue;
            texture.Use(_list, Dx12Usage.UnorderedAccess);
            new Span<uint>(indices, (int)Dx12RootSignatures.DrawIndexCount).Clear();
            (indices[0], indices[1], indices[4], indices[5]) = (_slotUavs[slot], texture.Uav, (uint)Layout.Width, (uint)Layout.Height);
            (indices[12], indices[13]) = (offset, planes);
            Dispatch("CSAiUnpack", indices, (Layout.Width + 7) / 8, (Layout.Height + 7) / 8);
            texture.Use(_list, Dx12Usage.Common);
        }

        _list.Submit();
        return true;
    }

    private nint _packPso, _unpackPso;

    private void Dispatch(string entry, uint* indices, int x, int y)
    {
        var state = entry == "CSAiPack"
            ? (_packPso != 0 ? _packPso : _packPso = _gpu.Pipelines.Compute("CSAiPack|standard", "CSAiPack"))
            : entry == "CSAiUnpack"
                ? (_unpackPso != 0 ? _unpackPso : _unpackPso = _gpu.Pipelines.Compute("CSAiUnpack|standard", "CSAiUnpack"))
                : _gpu.Pipelines.Compute(entry + "|standard", entry);
        _list.List.SetComputeRootSignature(_gpu.Pipelines.RootSignature);
        _list.List.SetPipelineState(state);
        _list.List.SetComputeRoot32BitConstants(Dx12RootSignatures.DrawIndices, Dx12RootSignatures.DrawIndexCount, indices, 0);
        _list.Dispatch((uint)Math.Max(x, 1), (uint)Math.Max(y, 1));
    }

    /// <summary>A queue-side signal of a shared fence after everything submitted to <paramref name="queue"/> so far.</summary>
    internal static void Signal(Dx12Queue queue, Dx12Fence fence, ulong value) =>
        Com.Check(queue.Queue.Signal(fence.Pointer, value), "ID3D12CommandQueue::Signal (AI bridge)");

    /// <summary>Waits (CPU) until the AI finished <paramref name="frame"/>: tests and exports only, never the preview.</summary>
    public bool WaitFinished(ulong frame, int timeoutMilliseconds) => _output.Wait(frame, timeoutMilliseconds);

    public void Dispose()
    {
        if (!_gpu.BackgroundCompute.WaitIdle(2000) && _gpu.CaptureRemoval() >= 0)
        {
            GpuNativeBreadcrumbs.Mark("AiBridge", "the background queue was busy at Dispose: the ring is kept");
            return;
        }

        foreach (var uav in _slotUavs)
        {
            if (uav != 0)
                _gpu.Descriptors.FreePersistent(uav);
        }

        _list.Dispose();
        _heap.Dispose();
        foreach (var handle in (ReadOnlySpan<nint>)[_inputHandle, _outputHandle])
        {
            if (handle != 0)
                HandPegApp.Native.Kernel32.CloseHandle(handle);
        }

        (_inputHandle, _outputHandle) = (0, 0);
        _input.Dispose();
        _output.Dispose();
        _stamps.Dispose();
    }
}

/// <summary>
/// F37 (Pass 6.0B2): the frame number each AI ring slot holds, published by the compositor (<see cref="AiTensorBridge.Pack"/>, before the slot
/// is written) in a small named section beside the ring (<see cref="NameOf"/>), so the AI side reads or acknowledges a slot only while it
/// holds exactly the frame asked for. The fences are cumulative timelines: without it, a frame the compositor skipped (never packed, or its
/// slot taken by another) would pass the input-fence wait once any later frame was packed and read another frame's stale contents.
/// </summary>
internal sealed unsafe class AiSlotStamps : IDisposable
{
    // Each slot's input frame (the compositor's), then each slot's output frame (F7: the AI side's, written before it signals the output).
    private const int Bytes = 2 * sizeof(long) * CompositorProtocol.AiRingSlots;
    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private readonly long* _frames;

    private AiSlotStamps(MemoryMappedFile mapping, MemoryMappedViewAccessor view)
    {
        (_mapping, _view) = (mapping, view);
        byte* at = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref at);
        _frames = (long*)(at + view.PointerOffset);
    }

    /// <summary>The section's name beside the ring heap <paramref name="heapName"/> (one per ring generation).</summary>
    public static string NameOf(string heapName) => heapName + ".Frames";

    /// <summary>The compositor's table, every slot holding no frame (0).</summary>
    public static AiSlotStamps Create(string heapName)
    {
        var mapping = MemoryMappedFile.CreateOrOpen(NameOf(heapName), Bytes);
        try
        {
            var stamps = new AiSlotStamps(mapping, mapping.CreateViewAccessor(0, Bytes));
            for (var slot = 0; slot < CompositorProtocol.AiRingSlots; slot++)
            {
                stamps.Publish(slot, 0);
                stamps.PublishOutput(slot, 0);
            }

            return stamps;
        }
        catch
        {
            mapping.Dispose();
            throw;
        }
    }

    /// <summary>The AI side's view (it writes only the output stamps); null while the compositor has not made it.</summary>
    public static AiSlotStamps? Open(string heapName)
    {
        MemoryMappedFile mapping;
        try
        {
            mapping = MemoryMappedFile.OpenExisting(NameOf(heapName), MemoryMappedFileRights.ReadWrite);
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        try
        {
            return new AiSlotStamps(mapping, mapping.CreateViewAccessor(0, Bytes));
        }
        catch
        {
            mapping.Dispose();
            throw;
        }
    }

    /// <summary>Compositor: <paramref name="slot"/> now holds <paramref name="frame"/> (0: none).</summary>
    public void Publish(int slot, ulong frame) => Volatile.Write(ref _frames[slot], (long)frame);

    /// <summary>The frame <paramref name="slot"/> holds (0: none).</summary>
    public ulong Frame(int slot) => (ulong)Volatile.Read(ref _frames[slot]);

    /// <summary>F7 (AI side): <paramref name="slot"/>'s outputs are <paramref name="frame"/>'s (written before its output signal is queued).</summary>
    public void PublishOutput(int slot, ulong frame) => Volatile.Write(ref _frames[CompositorProtocol.AiRingSlots + slot], (long)frame);

    /// <summary>The frame whose inference wrote <paramref name="slot"/>'s outputs (0: none).</summary>
    public ulong OutputFrame(int slot) => (ulong)Volatile.Read(ref _frames[CompositorProtocol.AiRingSlots + slot]);

    public void Dispose()
    {
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _mapping.Dispose();
    }
}

/// <summary>
/// The AI side of the bridge (HandPeg.AiWorker.exe's RingFrame jobs, tools\AiWorker; the contract test in-process): the ring and both fences
/// opened by name on its own device on the compositor's adapter, a queue of its own that waits for each input and signals each output.
/// </summary>
internal sealed unsafe class AiWorkerEndpoint : IDisposable
{
    private readonly Dx12Device _gpu;
    private readonly Dx12SharedHeap _heap;
    private readonly Dx12Fence _input, _output;
    private readonly Dx12Queue _queue;
    private readonly Dx12CommandList _list;
    private readonly (nint Buffer, uint Uav)[] _slots;
    private readonly AiSlotStamps _stamps;

    private AiWorkerEndpoint(Dx12Device gpu, AiRingLayout layout, Dx12SharedHeap heap, Dx12Fence input, Dx12Fence output, Dx12Queue queue, Dx12CommandList list,
        AiSlotStamps stamps)
    {
        (_gpu, Layout, _heap, _input, _output, _queue, _list, _stamps) = (gpu, layout, heap, input, output, queue, list, stamps);
        _slots = new (nint, uint)[CompositorProtocol.AiRingSlots];
        for (var slot = 0; slot < _slots.Length; slot++)
            _slots[slot] = AiTensorBridge.PlaceSlot(gpu, heap, layout, slot);
    }

    public AiRingLayout Layout { get; }

    /// <summary>Opens a bridge's ring and fences by name; null while they do not exist (the compositor has not made them yet).</summary>
    public static AiWorkerEndpoint? Open(Dx12Device gpu, string heapName, string inputFence, string outputFence, AiRingLayout? layout = null)
    {
        var ring = layout ?? AiRingLayout.Default;
        if (Dx12SharedHeap.Open(gpu, heapName, ring.HeapBytes) is not { } heap)
            return null;
        var stamps = AiSlotStamps.Open(heapName);
        var input = Dx12Fence.Open(gpu.Device, inputFence);
        var output = Dx12Fence.Open(gpu.Device, outputFence);
        if (stamps is null || input is null || output is null)
        {
            stamps?.Dispose();
            input?.Dispose();
            output?.Dispose();
            heap.Dispose();
            return null;
        }

        var queue = Dx12Queue.Create(gpu, D3D12.CommandListCompute, high: false, "AI worker");
        try
        {
            return new AiWorkerEndpoint(gpu, ring, heap, input, output, queue, Dx12CommandList.Create(gpu, queue, "AI worker"), stamps);
        }
        catch
        {
            queue.Dispose();
            input.Dispose();
            output.Dispose();
            heap.Dispose();
            stamps.Dispose();
            throw;
        }
    }

    /// <summary>
    /// F37: true while the slot of <paramref name="frame"/> holds exactly that frame (the compositor's published stamp) and the AI has not
    /// acknowledged it (the output fence is below it, so the compositor cannot retake the slot meanwhile). Only then is it read or signalled.
    /// </summary>
    public bool Holds(ulong frame) =>
        frame != 0 && frame > (ulong)Volatile.Read(ref _claimed) && _stamps.Frame(AiRingLayout.SlotOf(frame)) == frame && _output.Completed < frame;

    // F8: the newest frame this endpoint took (claimed before anything is recorded): a duplicate or older frame is refused even while the
    // first one's output signal is still queued (its acknowledgement could let the compositor retake a slot a second read would touch).
    private long _claimed;

    /// <summary>
    /// Runs inference for <paramref name="frame"/> on the endpoint's queue: GPU-waits for the input fence to reach it, records
    /// <paramref name="infer"/> (the slot's buffer and raw UAV; null runs the contract test's stand-in kernel), signals the output fence.
    /// False, recording and signalling nothing, unless the slot holds exactly that frame (F37, <see cref="Holds"/>).
    /// </summary>
    public bool Run(ulong frame, Action<Dx12CommandList, nint, uint>? infer = null)
    {
        if (!Holds(frame))
            return false;
        Volatile.Write(ref _claimed, (long)frame);
        var slot = AiRingLayout.SlotOf(frame);
        _queue.GpuWait(_input, frame);
        _list.Begin();
        if (infer is not null)
        {
            infer(_list, _slots[slot].Buffer, _slots[slot].Uav);
        }
        else
        {
            var indices = stackalloc uint[(int)Dx12RootSignatures.DrawIndexCount];
            indices[0] = _slots[slot].Uav;
            (indices[4], indices[5]) = ((uint)Layout.Width, (uint)Layout.Height);
            var origin = Layout.InputOffset(slot);
            (indices[12], indices[13], indices[14]) = ((uint)(Layout.DepthOffset(slot) - origin), (uint)(Layout.MotionVectorOffset(slot) - origin), (uint)(Layout.MatteOffset(slot) - origin));
            var state = _gpu.Pipelines.Compute("CSAiContractInfer|standard", "CSAiContractInfer");
            _list.List.SetComputeRootSignature(_gpu.Pipelines.RootSignature);
            _list.List.SetPipelineState(state);
            _list.List.SetComputeRoot32BitConstants(Dx12RootSignatures.DrawIndices, Dx12RootSignatures.DrawIndexCount, indices, 0);
            _list.Dispatch((uint)(Layout.Width / 2 + 7) / 8, (uint)(Layout.Height + 7) / 8);
        }

        _list.Submit();
        _stamps.PublishOutput(slot, frame); // F7: the slot's outputs are this frame's once its output signal lands
        AiTensorBridge.Signal(_queue, _output, frame);
        return true;
    }

    /// <summary>
    /// <see cref="Run"/> once the compositor has packed <paramref name="frame"/>: waits (CPU, at most <paramref name="timeoutMilliseconds"/>)
    /// for the input fence first, so a compositor that died, was remade or skipped the frame never leaves this queue a GPU-side wait that no
    /// signal ends (HandPeg.AiWorker.exe serves its jobs one at a time). False, recording nothing, when the frame was not packed in time, or
    /// the input fence passed it but its slot holds another frame (skipped: F37).
    /// </summary>
    public bool RunWhenPacked(ulong frame, int timeoutMilliseconds, Action<Dx12CommandList, nint, uint>? infer = null) =>
        frame != 0 && _input.Wait(frame, timeoutMilliseconds) && Run(frame, infer);

    /// <summary>Waits (CPU) until the endpoint's queue finished everything it was given, output signals included.</summary>
    public bool WaitIdle(int timeoutMilliseconds) => _queue.WaitIdle(timeoutMilliseconds);

    /// <summary>
    /// Review A1-1: the endpoint queue's ID3D12Fence, AddRef'd for the caller (who releases it), and the value after everything given to the
    /// queue so far: a reader whose own buffer a <see cref="ReadOnQueue"/> wrote keeps that buffer and its views until the fence passes the
    /// value, even once the read timed out or the endpoint is gone.
    /// </summary>
    public (nint Fence, ulong Value) RetainQueuePosition()
    {
        var fence = _queue.Fence.Pointer;
        Com.AddRef(fence);
        return (fence, _queue.Fence.LastSignaled);
    }

    // The Input read-back buffer (made on first ReadPacked, at the layout's Input size).
    private nint _readback;

    /// <summary>
    /// Reads <paramref name="frame"/>'s packed Input (NCHW FP16, 3 x H x W, display gamma 0..1) into <paramref name="rgb"/> once the compositor
    /// packed it (CPU wait, at most <paramref name="timeoutMilliseconds"/>), then signals the output fence with the frame so its slot is
    /// free again (a reader writes no outputs). False, recording nothing, when the frame was not packed in time; false, signalling nothing,
    /// when its slot holds another frame before or after the copy (F37: a skipped frame is never read nor acknowledged).
    /// </summary>
    public bool ReadPacked(ulong frame, int timeoutMilliseconds, Span<float> rgb)
    {
        if (!CopyPacked(frame, timeoutMilliseconds))
            return false;
        Com.Check(new D3D12ResourceRef(_readback).Map(writeOnly: false, out var data), "Map (AI ring read-back)");
        try
        {
            var halves = new ReadOnlySpan<Half>((void*)data, (int)Math.Min((ulong)rgb.Length, Layout.InputBytes / 2));
            for (var i = 0; i < halves.Length; i++)
                rgb[i] = (float)halves[i];
        }
        finally
        {
            new D3D12ResourceRef(_readback).Unmap();
        }

        return true;
    }

    /// <summary>A reader of a packed still's FP16 planes (3 x H x W) where they lie in the mapped read-back.</summary>
    public delegate void PackedReader(ReadOnlySpan<Half> planes);

    /// <summary>
    /// Pass 6.0B3: <see cref="ReadPacked(ulong, int, Span{float})"/> without the full-size float copy: <paramref name="read"/> takes the FP16
    /// planes in the mapped read-back, so a reader that resizes (SAM's square input) converts only the samples it uses. Same waits and
    /// acknowledgement; false, recording nothing, likewise.
    /// </summary>
    public bool ReadPacked(ulong frame, int timeoutMilliseconds, PackedReader read)
    {
        if (!CopyPacked(frame, timeoutMilliseconds))
            return false;
        Com.Check(new D3D12ResourceRef(_readback).Map(writeOnly: false, out var data), "Map (AI ring read-back)");
        try
        {
            read(new ReadOnlySpan<Half>((void*)data, (int)(Layout.InputBytes / 2)));
        }
        finally
        {
            new D3D12ResourceRef(_readback).Unmap();
        }

        return true;
    }

    // ReadPacked's wait, copy and acknowledgement: the packed slot into the read-back buffer, the output fence signalled with the frame.
    private bool CopyPacked(ulong frame, int timeoutMilliseconds)
    {
        var bytes = Layout.InputBytes;
        if (_readback == 0)
        {
            Com.Check(_gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(bytes), D3D12.StateCopyDest, null,
                out _readback), "CreateCommittedResource (AI ring read-back)");
        }

        return ReadOnQueue(frame, timeoutMilliseconds, (list, slot, _) => list.CopyBuffer(_readback, 0, slot, 0, bytes));
    }

    /// <summary>
    /// Pass 6.0B3 (review F8): <paramref name="read"/> records reading <paramref name="frame"/>'s packed slot (its buffer and raw UAV: a copy,
    /// or a kernel writing a buffer of the reader's own in VRAM) on the endpoint's queue once the compositor packed it (CPU wait, at most
    /// <paramref name="timeoutMilliseconds"/>); once that is done the frame is acknowledged as <see cref="ReadPacked(ulong, int, Span{float})"/>
    /// does (a reader writes no outputs). A null <paramref name="read"/> only acknowledges it (an embedding already cached: no pixel copied).
    /// False, recording nothing, when the frame was not packed in time; false, signalling nothing, when its slot holds another frame before
    /// or after the read (F37). Record nothing that can throw: resolve pipelines first.
    /// </summary>
    public bool ReadOnQueue(ulong frame, int timeoutMilliseconds, Action<Dx12CommandList, nint, uint>? read)
    {
        if (frame == 0 || !_input.Wait(frame, timeoutMilliseconds) || !Holds(frame))
            return false;
        Volatile.Write(ref _claimed, (long)frame); // F8
        var slot = AiRingLayout.SlotOf(frame);
        if (read is not null)
        {
            _queue.GpuWait(_input, frame);
            _list.Begin();
            try
            {
                read(_list, _slots[slot].Buffer, _slots[slot].Uav);
            }
            finally
            {
                _list.Submit();
            }

            if (!_queue.WaitIdle(timeoutMilliseconds))
                throw new TimeoutException("The AI ring read did not finish.");
        }

        // F37: the slot still holds the frame once the read is done (not retaken meanwhile), and only then is it acknowledged and used.
        if (_stamps.Frame(AiRingLayout.SlotOf(frame)) != frame)
            return false;
        AiTensorBridge.Signal(_queue, _output, frame);
        return true;
    }

    public void Dispose()
    {
        if (!_queue.WaitIdle(2000) && _gpu.CaptureRemoval() >= 0)
            return;
        Com.Release(ref _readback);
        foreach (var (_, uav) in _slots)
        {
            if (uav != 0)
                _gpu.Descriptors.FreePersistent(uav);
        }

        _list.Dispose();
        _queue.Dispose();
        _heap.Dispose();
        _input.Dispose();
        _output.Dispose();
        _stamps.Dispose();
    }
}

/// <summary>
/// The bridge's contract test (goldens call <see cref="Run"/>): layout alignment, a compositor ring opened by name on a second D3D12 device
/// (as the AI process would), a packed frame handed over by the input fence, the stand-in inference run on the other device's own queue,
/// its result read back here from the same VRAM (no copy between the devices), the output fence observed, and the preview's Graphics queue
/// untouched throughout. Returns the failures; empty when the contract holds.
/// </summary>
internal static unsafe class AiBridgeContract
{
    public static List<string> Run(Dx12Device gpu)
    {
        var failures = new List<string>();
        var layout = new AiRingLayout(64, 32);
        for (var slot = 0; slot < CompositorProtocol.AiRingSlots; slot++)
        {
            if (layout.InputOffset(slot) % D3D12.PlacementAlignment != 0 || layout.MatteOffset(slot) + layout.MatteBytes > layout.HeapBytes)
                failures.Add($"slot {slot} is misaligned or outside the heap");
        }

        if (AiRingLayout.SlotOf(CompositorProtocol.AiRingSlots + 1) != 1)
            failures.Add("SlotOf does not wrap");
        if (AiTensorBridge.Unavailable(gpu) is { } why)
        {
            failures.Add("skipped: " + why);
            return failures;
        }

        var baseName = "HandPegAiContract" + Environment.ProcessId + "_" + Environment.TickCount64;
        var graphicsBefore = gpu.Graphics.Fence.LastSignaled;
        using var bridge = AiTensorBridge.Create(gpu, baseName, 1, layout);
        Dx12Device? other = null;
        try
        {
            other = Dx12Device.Create(new Dx12DeviceOptions { Luid = gpu.AdapterLuid, ForceWarp = gpu.IsWarp, PipelineCacheFolder = "" });
        }
        catch (GpuException)
        {
            other = null; // one device per adapter only: the endpoint shares the compositor's device
        }

        try
        {
            using var endpoint = AiWorkerEndpoint.Open(other ?? gpu, bridge.HeapName, bridge.InputFenceName, bridge.OutputFenceName, layout);
            if (endpoint is null)
            {
                failures.Add("the AI side could not open the ring or its fences by name");
                return failures;
            }

            using var source = UniformSource(gpu, layout);
            if (!bridge.Pack(1, source.Srv, 0))
                failures.Add("Pack refused the first frame");

            // Frame numbers may skip: 1 + slots shares frame 1's slot, which the AI has not finished yet (nothing packed in between).
            if (bridge.Pack(1 + (ulong)CompositorProtocol.AiRingSlots, source.Srv, 0))
                failures.Add("Pack overwrote a slot whose frame the AI had not finished (frame numbers that skip)");
            if (!endpoint.Run(1))
                failures.Add("the AI side refused a frame its slot holds (F37 stamps)");
            if (!bridge.WaitFinished(1, 5000))
            {
                failures.Add("the output fence never reached frame 1");
                return failures;
            }

            // Read the AI's results straight out of the shared heap on the compositor's device.
            failures.AddRange(CheckStandIn(gpu, bridge, layout, 1));

            // Unpack into a layer texture through the GPU-side output-fence wait.
            using var matte = Dx12Texture.Create(gpu, layout.Width, layout.Height, Dxgi12Format.R16G16B16A16Float, D3D12.ResourceFlagAllowUnorderedAccess, Dx12Usage.Common);
            if (!bridge.Unpack(1, null, null, matte))
                failures.Add("Unpack refused a finished frame");
            if (bridge.Unpack(2, null, null, matte))
                failures.Add("Unpack accepted a frame the AI has not finished");

            // Frame numbers skip: frame 2 is never packed, frame 3 finishes, so the cumulative output fence passes 2 with slot 2 empty.
            if (!bridge.Pack(3, source.Srv, 0))
                failures.Add("Pack refused frame 3 on an empty slot");

            // F37: frame 2 was never packed and 1 + slots never took slot 1: the input fence passes both once 3 is packed, yet neither is read.
            if (endpoint.Run(2) || endpoint.Run(1 + (ulong)CompositorProtocol.AiRingSlots))
                failures.Add("the AI side ran a frame its slot does not hold (a skipped frame read stale slot contents)");
            if (!endpoint.Run(3))
                failures.Add("the AI side refused frame 3, which its slot holds");
            if (!bridge.WaitFinished(3, 5000))
            {
                failures.Add("the output fence never reached frame 3");
                return failures;
            }

            if (endpoint.Run(3))
                failures.Add("the AI side ran frame 3 again after acknowledging it (its slot may be retaken)");

            if (bridge.Unpack(2, null, null, matte))
                failures.Add("Unpack accepted a skipped frame once a later frame finished (stale slot)");

            // Packed jumps a whole ring ahead onto another slot (8 takes slot 0): frame 1 still owns slot 1, then 9 takes it.
            if (!bridge.Pack(8, source.Srv, 0))
                failures.Add("Pack refused frame 8 on an empty slot");
            if (!bridge.Unpack(1, null, null, matte))
                failures.Add("Unpack refused a finished frame whose slot no later frame took");
            if (!bridge.Pack(9, source.Srv, 0))
                failures.Add("Pack refused frame 9 on a slot whose frame the AI finished");
            if (bridge.Unpack(1, null, null, matte))
                failures.Add("Unpack accepted a frame whose slot a later frame took");

            // F7 / F8: frames 10 and 11 packed, 11 run twice in a row and 10 never: the second run of 11 is refused while its first
            // acknowledgement may still be queued, and the cumulative output fence passing 10 never makes its unwritten outputs Unpack's.
            if (!bridge.Pack(10, source.Srv, 0) || !bridge.Pack(11, source.Srv, 0))
                failures.Add("Pack refused frames 10 / 11 on slots whose frames the AI finished");
            var ranEleven = endpoint.Run(11);
            if (endpoint.Run(11))
                failures.Add("the AI side ran frame 11 twice (F8: a frame is claimed before its acknowledgement lands)");
            if (!ranEleven || !bridge.WaitFinished(11, 5000))
                failures.Add("the AI side did not run frame 11");
            else if (bridge.Unpack(10, null, null, matte))
                failures.Add("Unpack accepted a frame whose outputs the AI never wrote (F7: only the output fence passed it)");
            if (endpoint.Run(10))
                failures.Add("the AI side ran an older frame after a newer one (F8)");
            if (!gpu.BackgroundCompute.WaitIdle(5000))
                failures.Add("the background queue did not finish the unpack");
            if (gpu.Graphics.Fence.LastSignaled != graphicsBefore)
                failures.Add("the preview's Graphics queue was used by the AI bridge");
        }
        finally
        {
            other?.Dispose();
        }

        return failures;
    }

    /// <summary>
    /// A uniform linear-light source at the ring's size (R 0.25, G 0.5, B 0.75, packed to display gamma), cleared on BackgroundCompute and
    /// finished before it returns: the picture the stand-in inference's results are checked against (here and by the AiWorker golden).
    /// </summary>
    internal static Dx12Texture UniformSource(Dx12Device gpu, AiRingLayout layout)
    {
        var source = Dx12Texture.Create(gpu, layout.Width, layout.Height, Dxgi12Format.R16G16B16A16Float, D3D12.ResourceFlagAllowUnorderedAccess, Dx12Usage.Common);
        using var list = Dx12CommandList.Create(gpu, gpu.BackgroundCompute, "AI contract source");
        list.Begin();
        source.Use(list, Dx12Usage.UnorderedAccess);
        Dx12Kernels.Clear(gpu, list, source.Uav, layout.Width, layout.Height, new System.Numerics.Vector4(0.25f, 0.5f, 0.75f, 1));
        source.Use(list, Dx12Usage.Common);
        var done = list.Submit();
        if (!gpu.BackgroundCompute.Fence.Wait(done, 5000))
            GpuNativeBreadcrumbs.Mark("AiBridge", "the contract source's clear did not finish");
        return source;
    }

    /// <summary>
    /// Reads <paramref name="frame"/>'s slot back from the shared heap on the compositor's device (no copy between the processes or
    /// devices) and checks the stand-in inference's outputs for <see cref="UniformSource"/>; the failures, empty when they hold.
    /// </summary>
    internal static List<string> CheckStandIn(Dx12Device gpu, AiTensorBridge bridge, AiRingLayout layout, ulong frame)
    {
        var failures = new List<string>();
        var (depthAt, motionAt, matteAt) = bridge.PartOffsets(AiRingLayout.SlotOf(frame));
        var bytes = layout.SlotBytes;
        Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(bytes), D3D12.StateCopyDest, null, out var readback),
            "CreateCommittedResource (AI contract read-back)");
        try
        {
            using var list = Dx12CommandList.Create(gpu, gpu.BackgroundCompute, "AI contract read-back");
            list.Begin();
            list.CopyBuffer(readback, 0, bridge.SlotBuffer(frame), 0, bytes);
            var done = list.Submit();
            if (!gpu.BackgroundCompute.Fence.Wait(done, 5000))
            {
                failures.Add("the read-back never finished");
                return failures;
            }

            Com.Check(new D3D12ResourceRef(readback).Map(writeOnly: false, out var data), "Map (AI contract)");
            try
            {
                var halves = (Half*)data;
                var expected = (float)Math.Pow(0.25, 1 / 2.2);
                Check(failures, "input R", (float)halves[0], expected);
                Check(failures, "depth", (float)halves[depthAt / 2 + 37], expected);
                Check(failures, "motion x", (float)halves[motionAt / 2 + 5], (float)Math.Pow(0.5, 1 / 2.2));
                Check(failures, "motion y", (float)halves[motionAt / 2 + layout.Width * layout.Height + 5], -(float)Math.Pow(0.5, 1 / 2.2));
                Check(failures, "matte", (float)halves[matteAt / 2 + layout.Width * layout.Height - 1], (float)Math.Pow(0.75, 1 / 2.2));
            }
            finally
            {
                new D3D12ResourceRef(readback).Unmap();
            }
        }
        finally
        {
            Com.Release(ref readback);
        }

        return failures;
    }

    private static void Check(List<string> failures, string what, float actual, float expected)
    {
        if (!(Math.Abs(actual - expected) < 0.01f))
            failures.Add($"{what}: {actual:0.0000}, expected {expected:0.0000}");
    }
}
