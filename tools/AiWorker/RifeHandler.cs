using System.IO;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Tools.AiWorker;

/// <summary>
/// RIFE frame generation for the compositor that started this worker (RifeBridge). An Interpolate job names the RIFE ring's frame
/// (RingFrame), its generation (Flags), its size (Width x Height) and the timestep (Param0). The ring is opened by name on this worker's
/// device on the compositor's adapter; once the input fence passes the frame, FrameA and FrameB (NCHW FP16, display gamma) are staged
/// through a read-back buffer into ONNX Runtime (DirectML on the adapter, else the processor), and the in-between goes back into the
/// slot's Output part through an upload buffer before the output fence is signalled with the frame. Inputs bind by the model's own
/// signature: three inputs (frame, frame, timestep), two (the frames' six channels, timestep), or one (seven channels: both frames and
/// the timestep plane). A ring generation that is gone answers StaleRing; no model, ModelMissing.
/// </summary>
internal sealed unsafe class RifeHandler : IAiJobHandler, IDisposable
{
    /// <summary>How long a job waits for the compositor to pack its frames.</summary>
    public const int PackedWithinMilliseconds = 2000;

    private OrtSession? _session;
    private Ring? _ring;

    public IReadOnlyList<AiJobKind> Kinds { get; } = [AiJobKind.Interpolate];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        if (!context.ZeroCopy)
        {
            context.Say("RIFE runs on the compositor's adapter.");
            return AiJobStatus.Unsupported;
        }

        if (!AiModels.Installed(AiModelId.Rife))
        {
            context.Say("RIFE is not downloaded yet.");
            return AiJobStatus.ModelMissing;
        }

        if (job.RingFrame <= 0 || job.Width < RifeRingLayout.Multiple || job.Height < RifeRingLayout.Multiple)
            return AiJobStatus.Failed;
        var layout = new RifeRingLayout(job.Width, job.Height);
        if (Open(context, job.Flags, layout) is not { } ring)
        {
            context.Say("RIFE ring generation " + job.Flags + " is gone.");
            return AiJobStatus.StaleRing;
        }

        var frame = (ulong)job.RingFrame;
        if (!ring.Input.Wait(frame, PackedWithinMilliseconds))
            return AiJobStatus.TimedOut;

        var (planes, t) = (3 * layout.Width * layout.Height, Math.Clamp(float.IsFinite(job.Param0) ? job.Param0 : 0.5f, 0, 1));
        var (a, b) = ring.ReadFrames(RifeRingLayout.SlotOf(frame), planes);
        var session = _session ??= OrtSession.Create(Path.Combine(AiModels.Folder, AiModels.Of(AiModelId.Rife).Files[0].Name),
            context.Arguments.Provider == AiExecutionProvider.DirectML ? AiExecutionProvider.DirectML : AiExecutionProvider.Cpu, Adapter(context));
        var outputs = session.Run(Inputs(session, a, b, t, layout));
        if (outputs.Length == 0 || outputs[0].Data.Length < planes)
        {
            context.Say("RIFE returned no picture of the ring's size.");
            return AiJobStatus.Failed;
        }

        ring.WriteOutput(RifeRingLayout.SlotOf(frame), outputs[0].Data.AsSpan(0, planes), frame);
        return AiJobStatus.Done;
    }

    // The model's inputs by its signature (see the class summary).
    private static List<OrtTensor> Inputs(OrtSession session, float[] a, float[] b, float t, RifeRingLayout layout)
    {
        var (w, h) = ((long)layout.Width, (long)layout.Height);
        var timestep = new float[layout.Width * layout.Height];
        Array.Fill(timestep, t);
        var names = session.Inputs;
        if (names.Count >= 3)
            return [new(names[0], [1, 3, h, w], a), new(names[1], [1, 3, h, w], b), new(names[2], [1, 1, h, w], timestep)];
        var both = a.Concat(b);
        return names.Count == 2
            ? [new(names[0], [1, 6, h, w], [.. both]), new(names[1], [1, 1, h, w], timestep)]
            : [new(names[0], [1, 7, h, w], [.. both, .. timestep])];
    }

    private static int Adapter(AiWorkerContext context) =>
        GpuAdapters.All.FirstOrDefault(a => a.Luid == context.Arguments.Luid && context.Arguments.Luid != 0)?.Index ?? Math.Max(context.Arguments.AdapterIndex, 0);

    private Ring? Open(AiWorkerContext context, int generation, RifeRingLayout layout)
    {
        if (_ring is { } kept && kept.Generation == generation && kept.Layout == layout)
            return kept;
        _ring?.Dispose();
        _ring = Ring.Open(context.Device, context.Arguments.CompositorBaseName, generation, layout);
        return _ring;
    }

    public void Dispose()
    {
        _ring?.Dispose();
        _ring = null;
        _session?.Dispose();
        _session = null;
    }

    /// <summary>One RIFE ring opened by name, with a queue and staging buffers of this worker's own.</summary>
    private sealed class Ring : IDisposable
    {
        private readonly Dx12Device _gpu;
        private readonly Dx12SharedHeap _heap;
        private readonly Dx12Queue _queue;
        private readonly Dx12CommandList _list;
        private readonly (nint A, nint B, nint Output)[] _parts;
        private nint _readback, _upload;

        private Ring(Dx12Device gpu, int generation, RifeRingLayout layout, Dx12SharedHeap heap, Dx12Fence input, Dx12Fence output, Dx12Queue queue, Dx12CommandList list)
        {
            (_gpu, Generation, Layout, _heap, Input, Output, _queue, _list) = (gpu, generation, layout, heap, input, output, queue, list);
            _parts = new (nint, nint, nint)[RifeRingLayout.Slots];
            for (var slot = 0; slot < _parts.Length; slot++)
            {
                _parts[slot] = (heap.PlaceBuffer(layout.FrameAOffset(slot), layout.FrameBytes, "RIFE A"), heap.PlaceBuffer(layout.FrameBOffset(slot), layout.FrameBytes, "RIFE B"),
                    heap.PlaceBuffer(layout.OutputOffset(slot), layout.OutputBytes, "RIFE out"));
            }

            Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(2 * layout.FrameBytes), D3D12.StateCopyDest, null,
                out _readback), "CreateCommittedResource (RIFE read-back)");
            Com.Check(gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeUpload), D3D12.HeapFlagNone, D3D12.Buffer(layout.OutputBytes), D3D12.StateGenericRead, null,
                out _upload), "CreateCommittedResource (RIFE upload)");
        }

        public int Generation { get; }

        public RifeRingLayout Layout { get; }

        public Dx12Fence Input { get; }

        public Dx12Fence Output { get; }

        public static Ring? Open(Dx12Device gpu, string compositor, int generation, RifeRingLayout layout)
        {
            if (Dx12SharedHeap.Open(gpu, AiWorkerProtocol.RifeRingHeap(compositor, generation), layout.HeapBytes) is not { } heap)
                return null;
            var input = Dx12Fence.Open(gpu.Device, AiWorkerProtocol.RifeInputFence(compositor, generation));
            var output = Dx12Fence.Open(gpu.Device, AiWorkerProtocol.RifeOutputFence(compositor, generation));
            if (input is null || output is null)
            {
                input?.Dispose();
                output?.Dispose();
                heap.Dispose();
                return null;
            }

            var queue = Dx12Queue.Create(gpu, D3D12.CommandListCompute, high: false, "AI worker RIFE");
            try
            {
                return new Ring(gpu, generation, layout, heap, input, output, queue, Dx12CommandList.Create(gpu, queue, "AI worker RIFE"));
            }
            catch
            {
                queue.Dispose();
                input.Dispose();
                output.Dispose();
                heap.Dispose();
                throw;
            }
        }

        /// <summary>The slot's two frames as floats (NCHW, <paramref name="planes"/> values each).</summary>
        public (float[] A, float[] B) ReadFrames(int slot, int planes)
        {
            var bytes = Layout.FrameBytes;
            _list.Begin();
            _list.CopyBuffer(_readback, 0, _parts[slot].A, 0, bytes);
            _list.CopyBuffer(_readback, bytes, _parts[slot].B, 0, bytes);
            if (!_queue.Fence.Wait(_list.Submit(), PackedWithinMilliseconds))
                throw new TimeoutException("The RIFE read-back did not finish.");
            Com.Check(new D3D12ResourceRef(_readback).Map(writeOnly: false, out var data), "Map (RIFE read-back)");
            try
            {
                var halves = (Half*)data;
                var (a, b) = (new float[planes], new float[planes]);
                var second = (int)(bytes / 2);
                for (var i = 0; i < planes; i++)
                    (a[i], b[i]) = ((float)halves[i], (float)halves[second + i]);
                return (a, b);
            }
            finally
            {
                new D3D12ResourceRef(_readback).Unmap();
            }
        }

        /// <summary>Writes the in-between into the slot's Output part and signals the output fence with <paramref name="frame"/> after it.</summary>
        public void WriteOutput(int slot, ReadOnlySpan<float> picture, ulong frame)
        {
            Com.Check(new D3D12ResourceRef(_upload).Map(writeOnly: true, out var data), "Map (RIFE upload)");
            try
            {
                var halves = (Half*)data;
                for (var i = 0; i < picture.Length; i++)
                    halves[i] = (Half)Math.Clamp(picture[i], 0f, 1f);
            }
            finally
            {
                new D3D12ResourceRef(_upload).Unmap();
            }

            _list.Begin();
            _list.CopyBuffer(_parts[slot].Output, 0, _upload, 0, (ulong)picture.Length * 2);
            _list.Submit();
            AiTensorBridge.Signal(_queue, Output, frame);
            if (!_queue.WaitIdle(PackedWithinMilliseconds))
                throw new TimeoutException("The RIFE upload did not finish.");
        }

        public void Dispose()
        {
            if (!_queue.WaitIdle(2000) && _gpu.CaptureRemoval() >= 0)
                return;
            Com.Release(ref _readback);
            Com.Release(ref _upload);
            _list.Dispose();
            _queue.Dispose();
            _heap.Dispose();
            Input.Dispose();
            Output.Dispose();
        }
    }
}
