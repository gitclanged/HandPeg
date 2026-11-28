using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor.Dx12;

/// <summary>
/// The zero-copy AI bridge's VRAM ring layout (Pass 6.0A seam; HandPeg.AiWorker.exe opens it by name from 6.0B: AiJobKind.RingFrame jobs
/// carry the ring's generation and this layout, AiWorkerEndpoint.RunWhenPacked serves them). One shared heap of
/// buffers (D3D12_HEAP_FLAG_SHARED | ALLOW_ONLY_BUFFERS, valid on every resource heap tier) on the compositor's adapter, named
/// <see cref="CompositorProtocol.AiRingHeap"/>, holding <see cref="CompositorProtocol.AiRingSlots"/> slots. Per slot, at the inference size
/// W x H, each part 64 KB aligned:
/// <code>
///   Input          NCHW FP16, 3 x H x W   the compositor's tensor packer kernel writes it from the layer's NV12 / RGBA16F frame
///   Depth          FP16, 1 x H x W        the AI worker writes the three outputs
///   MotionVectors  FP16, 2 x H x W        (x, y) in output pixels per frame
///   AiMatte        FP16, 1 x H x W        0 background to 1 subject
/// </code>
/// Handshake: two shared timeline fences. The compositor signals <see cref="CompositorProtocol.AiInputFence"/> with a frame number once a
/// slot's input is packed (slot = frame % slots); the AI worker waits on it on its own queue (GPU-side), runs, and signals
/// <see cref="CompositorProtocol.AiOutputFence"/> with the same number; the compositor's background-compute queue waits for that value
/// (GPU-side, never the preview's queues) before its unpack pass writes the layer's Depth / MotionVectors / AiMatte textures, which the
/// layer's reserved bindless slots view (<see cref="Dx12Bindless.LayerDepth"/>...). The preview never waits on the AI: a layer whose result is
/// not ready keeps its null views (GpuLayerDescriptor.AiInputs).
/// </summary>
internal readonly record struct AiRingLayout(int Width, int Height)
{
    /// <summary>The default inference size: 1024 x 576 (16:9), about 8 MB a slot.</summary>
    public static AiRingLayout Default { get; } = new(1024, 576);

    private const ulong Align = D3D12.PlacementAlignment;

    private ulong Pixels => (ulong)Math.Max(Width, 1) * (ulong)Math.Max(Height, 1);

    private static ulong Round(ulong bytes) => (bytes + Align - 1) & ~(Align - 1);

    public ulong InputBytes => Round(3 * Pixels * 2);

    public ulong DepthBytes => Round(Pixels * 2);

    public ulong MotionVectorBytes => Round(2 * Pixels * 2);

    public ulong MatteBytes => Round(Pixels * 2);

    public ulong SlotBytes => InputBytes + DepthBytes + MotionVectorBytes + MatteBytes;

    public ulong HeapBytes => SlotBytes * CompositorProtocol.AiRingSlots;

    public ulong InputOffset(int slot) => (ulong)Wrap(slot) * SlotBytes;

    public ulong DepthOffset(int slot) => InputOffset(slot) + InputBytes;

    public ulong MotionVectorOffset(int slot) => DepthOffset(slot) + DepthBytes;

    public ulong MatteOffset(int slot) => MotionVectorOffset(slot) + MotionVectorBytes;

    /// <summary>The slot a frame number uses.</summary>
    public static int SlotOf(ulong frame) => (int)(frame % CompositorProtocol.AiRingSlots);

    private static int Wrap(int slot) => ((slot % CompositorProtocol.AiRingSlots) + CompositorProtocol.AiRingSlots) % CompositorProtocol.AiRingSlots;
}

/// <summary>
/// A heap shared with another process by name (ID3D12Device::CreateSharedHandle / OpenSharedHandleByName), with buffers placed in it. Both
/// processes must be on the same adapter (the AI worker opens it on the LUID the control block reports).
/// </summary>
internal sealed unsafe class Dx12SharedHeap : IDisposable
{
    private readonly Dx12Device _gpu;
    private nint _heap, _handle;
    private readonly List<nint> _buffers = [];

    private Dx12SharedHeap(Dx12Device gpu, nint heap, nint handle, ulong size)
    {
        _gpu = gpu;
        _heap = heap;
        _handle = handle;
        Size = size;
    }

    public nint Heap => _heap;

    public ulong Size { get; }

    /// <summary>Makes a shared buffer heap of <paramref name="size"/> bytes and names it <paramref name="name"/> for other processes.</summary>
    public static Dx12SharedHeap Create(Dx12Device gpu, ulong size, string name)
    {
        size = (size + D3D12.PlacementAlignment - 1) & ~(D3D12.PlacementAlignment - 1);
        var desc = new HeapDesc
        {
            SizeInBytes = size,
            Properties = D3D12.Heap(D3D12.HeapTypeDefault),
            Alignment = D3D12.PlacementAlignment,
            Flags = D3D12.HeapFlagShared | D3D12.HeapFlagAllowOnlyBuffers,
        };
        Com.Check(gpu.Device.CreateHeap(desc, out var heap), "CreateHeap (shared)");
        D3D12.Name(heap, "HandPeg shared heap " + name);
        var hr = gpu.Device.CreateSharedHandle(heap, name, out var handle);
        if (hr < 0)
        {
            Com.Release(ref heap);
            Com.Check(hr, "CreateSharedHandle (heap)");
        }

        return new Dx12SharedHeap(gpu, heap, handle, size);
    }

    /// <summary>Opens another process's shared heap by name; null when it is not there (yet).</summary>
    public static Dx12SharedHeap? Open(Dx12Device gpu, string name, ulong expectedSize)
    {
        if (gpu.Device.OpenSharedHandleByName(name, out var handle) < 0 || handle == 0)
            return null;
        if (gpu.Device.OpenSharedHandle(handle, Iid.D3D12Heap, out var heap) < 0 || heap == 0)
        {
            HandPegApp.Native.Kernel32.CloseHandle(handle);
            return null;
        }

        return new Dx12SharedHeap(gpu, heap, handle, expectedSize);
    }

    /// <summary>A buffer placed at <paramref name="offset"/> (UAV-capable: kernels write it); it lives as long as the heap.</summary>
    public nint PlaceBuffer(ulong offset, ulong bytes, string name)
    {
        var desc = D3D12.Buffer(bytes, D3D12.ResourceFlagAllowUnorderedAccess);
        Com.Check(_gpu.Device.CreatePlacedResource(_heap, offset, desc, D3D12.StateCommon, null, out var buffer), "CreatePlacedResource (shared " + name + ")");
        D3D12.Name(buffer, name);
        _buffers.Add(buffer);
        return buffer;
    }

    public void Dispose()
    {
        for (var i = 0; i < _buffers.Count; i++)
        {
            var buffer = _buffers[i];
            Com.Release(ref buffer);
        }

        _buffers.Clear();
        Com.Release(ref _heap);
        if (_handle != 0)
        {
            HandPegApp.Native.Kernel32.CloseHandle(_handle);
            _handle = 0;
        }
    }
}
