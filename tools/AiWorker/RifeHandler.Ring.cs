using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;

namespace HandPegApp.Tools.AiWorker;

internal sealed unsafe partial class RifeHandler
{
    /// <summary>
    /// The staged path's inputs for one session signature at one layout, made once (no float arrays or concatenation per frame): the
    /// frames' and timestep's parts of one array per model input, and the tensors over them.
    /// </summary>
    private sealed class StagedInputs
    {
        private float _timestep = float.NaN;

        public StagedInputs(OrtSession session, RifeRingLayout layout)
        {
            (Session, Layout) = (session, layout);
            var (w, h) = ((long)layout.Width, (long)layout.Height);
            var pixels = layout.Width * layout.Height;
            Planes = 3 * pixels;
            var names = session.Inputs;
            if (names.Count >= 3)
            {
                float[] a = new float[Planes], b = new float[Planes], t = new float[pixels];
                (A, B, T) = (new ArraySegment<float>(a), new ArraySegment<float>(b), new ArraySegment<float>(t));
                Tensors = [new(names[0], [1, 3, h, w], a), new(names[1], [1, 3, h, w], b), new(names[2], [1, 1, h, w], t)];
            }
            else if (names.Count == 2)
            {
                float[] both = new float[2 * Planes], t = new float[pixels];
                (A, B, T) = (new ArraySegment<float>(both, 0, Planes), new ArraySegment<float>(both, Planes, Planes), new ArraySegment<float>(t));
                Tensors = [new(names[0], [1, 6, h, w], both), new(names[1], [1, 1, h, w], t)];
            }
            else
            {
                var all = new float[2 * Planes + pixels];
                (A, B, T) = (new ArraySegment<float>(all, 0, Planes), new ArraySegment<float>(all, Planes, Planes), new ArraySegment<float>(all, 2 * Planes, pixels));
                Tensors = [new(names.Count > 0 ? names[0] : "input", [1, 7, h, w], all)];
            }
        }

        public OrtSession Session { get; }

        public RifeRingLayout Layout { get; }

        /// <summary>Values in one frame (3 x H x W).</summary>
        public int Planes { get; }

        public ArraySegment<float> A { get; }

        public ArraySegment<float> B { get; }

        public ArraySegment<float> T { get; }

        public IReadOnlyList<OrtTensor> Tensors { get; }

        /// <summary>Fills the timestep plane with <paramref name="t"/>, only when it changed.</summary>
        public void SetTimestep(float t)
        {
            if (t.Equals(_timestep))
                return;
            T.AsSpan().Fill(t);
            _timestep = t;
        }
    }

    /// <summary>
    /// One RIFE ring opened by name on the handler's queue: per slot FrameA, FrameB, Timestep and Output placed in the shared heap, their
    /// bound tensors (wrapped on first zero-copy use, unwrapped once the queue is idle), and the staged path's read-back and upload buffers
    /// (made on first staged use, at the layout's size).
    /// </summary>
    private sealed class Ring : IDisposable
    {
        private readonly Dx12Device _gpu;
        private readonly Dx12SharedHeap _heap;
        private readonly Dx12Queue _queue;
        private readonly Dx12CommandList _list;
        private readonly (nint A, nint B, nint Timestep, nint Output)[] _parts;
        private readonly (nint Value, nint Allocation)[]?[] _bound;

        // The timestep each slot's Timestep part holds (NaN: not written); the compositor never writes it.
        private readonly float[] _slotTimesteps;
        private float _uploadTimestep = float.NaN;

        // The queue's fence value that marks the last timestep copy out of _timestepUpload done (0: none submitted).
        private ulong _timestepCopied;
        private nint _readback, _upload, _timestepUpload;

        private Ring(Dx12Device gpu, int generation, RifeRingLayout layout, Dx12SharedHeap heap, Dx12Fence input, Dx12Fence output, Dx12Queue queue, Dx12CommandList list)
        {
            (_gpu, Generation, Layout, _heap, Input, Output, _queue, _list) = (gpu, generation, layout, heap, input, output, queue, list);
            _parts = new (nint, nint, nint, nint)[RifeRingLayout.Slots];
            _bound = new (nint, nint)[]?[RifeRingLayout.Slots];
            _slotTimesteps = new float[RifeRingLayout.Slots];
            Array.Fill(_slotTimesteps, float.NaN);
            for (var slot = 0; slot < _parts.Length; slot++)
            {
                _parts[slot] = (heap.PlaceBuffer(layout.FrameAOffset(slot), layout.FrameBytes, "RIFE A"), heap.PlaceBuffer(layout.FrameBOffset(slot), layout.FrameBytes, "RIFE B"),
                    heap.PlaceBuffer(layout.TimestepOffset(slot), layout.TimestepBytes, "RIFE t"), heap.PlaceBuffer(layout.OutputOffset(slot), layout.OutputBytes, "RIFE out"));
            }
        }

        public int Generation { get; }

        public RifeRingLayout Layout { get; }

        public Dx12Fence Input { get; }

        public Dx12Fence Output { get; }

        // F8 (Pass 6.0B2): the frame each slot was last taken for (0: none), set before either path reads it.
        private readonly ulong[] _claimed = new ulong[RifeRingLayout.Slots];

        /// <summary>The frame <paramref name="slot"/> was last taken for (0: none): a job for that frame again is refused, never read twice.</summary>
        public ulong Claimed(int slot) => _claimed[slot];

        /// <summary>Takes <paramref name="frame"/> in <paramref name="slot"/> before anything reads or records it.</summary>
        public void Claim(int slot, ulong frame) => _claimed[slot] = frame;

        private int Pixels => Layout.Width * Layout.Height;

        public static Ring? Open(Dx12Device gpu, string compositor, int generation, RifeRingLayout layout, Dx12Queue queue, Dx12CommandList list)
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

            try
            {
                return new Ring(gpu, generation, layout, heap, input, output, queue, list);
            }
            catch
            {
                input.Dispose();
                output.Dispose();
                heap.Dispose();
                throw;
            }
        }

        // Per-slot cached binding arrays (avoiding two (string, nint)[] allocations every 60 fps RIFE frame).
        private readonly (string Name, nint Value)[][] _boundInputs = new (string, nint)[RifeRingLayout.Slots][];
        private readonly (string Name, nint Value)[][] _boundOutputs = new (string, nint)[RifeRingLayout.Slots][];

        /// <summary>
        /// The zero-copy path: the queue GPU-waits the input fence for <paramref name="frame"/>, the slot's Timestep part gets
        /// <paramref name="t"/>, the session runs on the slot's bound buffers and the queue signals the output fence with the frame.
        /// False when the queue did not finish in time.
        /// </summary>
        public bool RunBound(OrtSession session, int slot, float t, ulong frame)
        {
            var done = false;
            try
            {
                _queue.GpuWait(Input, frame);
                if (!WriteTimestep(slot, t))
                    return false;
                var bound = _bound[slot] ??= Wrap(slot);
                var inputs = _boundInputs[slot] ??= [(session.Inputs[0], bound[0].Value), (session.Inputs[1], bound[1].Value), (session.Inputs[2], bound[2].Value)];
                var outputs = _boundOutputs[slot] ??= [(session.Outputs[0], bound[3].Value)];
                session.RunBound(inputs, outputs);
                AiTensorBridge.Signal(_queue, Output, frame);
                done = _queue.WaitIdle(PackedWithinMilliseconds);
                return done;
            }
            finally
            {
                // A job that timed out or threw may leave the slot's timestep copy unfinished: never trust it.
                if (!done)
                    _slotTimesteps[slot] = float.NaN;
            }
        }

        // The slot's four parts as FP16 tensors (frames and output 1 x 3 x H x W, timestep 1 x 1 x H x W).
        private (nint, nint)[] Wrap(int slot)
        {
            var (w, h) = ((long)Layout.Width, (long)Layout.Height);
            var (a, b, timestep, output) = _parts[slot];
            var made = new (nint, nint)[4];
            try
            {
                made[0] = OrtSession.Wrap(a, [1, 3, h, w], OrtSession.TensorFloat16);
                made[1] = OrtSession.Wrap(b, [1, 3, h, w], OrtSession.TensorFloat16);
                made[2] = OrtSession.Wrap(timestep, [1, 1, h, w], OrtSession.TensorFloat16);
                made[3] = OrtSession.Wrap(output, [1, 3, h, w], OrtSession.TensorFloat16);
                return made;
            }
            catch
            {
                foreach (var tensor in made)
                    OrtSession.Unwrap(tensor);
                throw;
            }
        }

        // Copies t (FP16, every element) into the slot's Timestep part on the queue, when the slot does not hold it already.
        // False when the previous copy out of the upload buffer has not finished in time (a job that timed out left it in flight).
        private bool WriteTimestep(int slot, float t)
        {
            if (t.Equals(_slotTimesteps[slot]))
                return true;
            var bytes = (ulong)Pixels * 2;
            if (_timestepUpload == 0)
            {
                Com.Check(_gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeUpload), D3D12.HeapFlagNone, D3D12.Buffer(Layout.TimestepBytes), D3D12.StateGenericRead,
                    null, out _timestepUpload), "CreateCommittedResource (RIFE timestep upload)");
            }

            // The upload buffer is rewritten only once the GPU finished the last copy out of it (a timed-out job may leave it in flight).
            if (!t.Equals(_uploadTimestep))
            {
                if (_timestepCopied != 0 && !_queue.Fence.Wait(_timestepCopied, PackedWithinMilliseconds))
                    return false;
                Com.Check(new D3D12ResourceRef(_timestepUpload).Map(writeOnly: true, out var data), "Map (RIFE timestep upload)");
                try
                {
                    new Span<Half>((void*)data, Pixels).Fill((Half)t);
                }
                finally
                {
                    new D3D12ResourceRef(_timestepUpload).Unmap();
                }

                _uploadTimestep = t;
            }

            _list.Begin();
            _list.CopyBuffer(_parts[slot].Timestep, 0, _timestepUpload, 0, bytes);
            _timestepCopied = _list.Submit();
            _slotTimesteps[slot] = t;
            return true;
        }

        /// <summary>The staged path: the slot's two frames (NCHW, 3 x H x W values each) into <paramref name="a"/> and <paramref name="b"/>.</summary>
        public void ReadFrames(int slot, ulong frame, Span<float> a, Span<float> b)
        {
            var bytes = Layout.FrameBytes;
            if (_readback == 0)
            {
                Com.Check(_gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeReadback), D3D12.HeapFlagNone, D3D12.Buffer(2 * bytes), D3D12.StateCopyDest, null,
                    out _readback), "CreateCommittedResource (RIFE read-back)");
            }

            _queue.GpuWait(Input, frame);
            _list.Begin();
            _list.CopyBuffer(_readback, 0, _parts[slot].A, 0, bytes);
            _list.CopyBuffer(_readback, bytes, _parts[slot].B, 0, bytes);
            if (!_queue.Fence.Wait(_list.Submit(), PackedWithinMilliseconds))
                throw new TimeoutException("The RIFE read-back did not finish.");
            Com.Check(new D3D12ResourceRef(_readback).Map(writeOnly: false, out var data), "Map (RIFE read-back)");
            try
            {
                // Sequential read of frame A then frame B for cache/prefetch efficiency over read-back memory.
                var halvesA = (Half*)data;
                var halvesB = halvesA + (int)(bytes / 2);
                var count = a.Length;
                for (var i = 0; i < count; i++)
                    a[i] = (float)halvesA[i];
                for (var i = 0; i < count; i++)
                    b[i] = (float)halvesB[i];
            }
            finally
            {
                new D3D12ResourceRef(_readback).Unmap();
            }
        }

        /// <summary>The staged path: writes the in-between into the slot's Output part and signals the output fence with <paramref name="frame"/> after it.</summary>
        public void WriteOutput(int slot, ReadOnlySpan<float> picture, ulong frame)
        {
            if (_upload == 0)
            {
                Com.Check(_gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeUpload), D3D12.HeapFlagNone, D3D12.Buffer(Layout.OutputBytes), D3D12.StateGenericRead, null,
                    out _upload), "CreateCommittedResource (RIFE upload)");
            }

            Com.Check(new D3D12ResourceRef(_upload).Map(writeOnly: true, out var data), "Map (RIFE upload)");
            try
            {
                // Stage into L1 stack chunks before copying into Write-Combining upload memory to avoid 2-byte WC fragmentation.
                Span<Half> chunk = stackalloc Half[512];
                var dst = (Half*)data;
                var total = picture.Length;
                var offset = 0;
                while (offset < total)
                {
                    var take = Math.Min(chunk.Length, total - offset);
                    for (var i = 0; i < take; i++)
                        chunk[i] = (Half)Math.Clamp(picture[offset + i], 0f, 1f);
                    fixed (Half* src = chunk)
                        Buffer.MemoryCopy(src, dst + offset, (long)(total - offset) * sizeof(Half), (long)take * sizeof(Half));
                    offset += take;
                }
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

        /// <summary>Waits for the queue (shared with the next ring), then unwraps the bound tensors and lets go of the buffers, heap and fences.</summary>
        public void Dispose()
        {
            if (!_queue.WaitIdle(2000) && _gpu.CaptureRemoval() >= 0)
                return;
            Release();
        }

        /// <summary>
        /// Unwraps the bound tensors and lets go of the buffers, heap and fences, once the queue is past the ring's work: from Dispose after
        /// the queue went idle, or from the handler's retirement sweep (F41) once the queue's fence passed the value retired with it.
        /// </summary>
        public void Release()
        {
            foreach (var bound in _bound)
            {
                foreach (var tensor in bound ?? Array.Empty<(nint Value, nint Allocation)>())
                    OrtSession.Unwrap(tensor);
            }

            Array.Clear(_bound);
            Com.Release(ref _readback);
            Com.Release(ref _upload);
            Com.Release(ref _timestepUpload);
            _heap.Dispose();
            Input.Dispose();
            Output.Dispose();
        }
    }
}
