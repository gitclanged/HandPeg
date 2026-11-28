using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Services;

namespace HandPegApp.Tools.AiWorker;

// ----- Pass 6.0C: Zero-copy DX12 <-> CUDA shared-handle interop -----
//
// Wraps NVIDIA CUDA Driver API (nvcuda.dll) external memory and external semaphore P/Invoke entry points so HandPeg.AiWorker can
// import the compositor's shared D3D12 heap (D3D12_HEAP_FLAG_SHARED) and shared timeline fences (ID3D12Device::CreateSharedHandle)
// directly into a CUDA context on the same adapter LUID without copying frames through system memory.
//
// Safe on AMD, Intel, Qualcomm/ARM64 and driverless systems: IsDriverAvailable probes nvcuda.dll via NativeLibrary.TryLoad before
// any P/Invoke entry point is touched, so DllNotFoundException never escapes.

/// <summary>CUDA Driver API status codes (CUresult in cuda.h).</summary>
internal enum CuResult
{
    Success = 0,
    InvalidValue = 1,
    OutOfMemory = 2,
    NotInitialized = 3,
    Deinitialized = 4,
    NoDevice = 100,
    InvalidDevice = 101,
    InvalidContext = 201,
    OperatingSystem = 304,
    InvalidHandle = 400,
    NotReady = 600,
    NotSupported = 801,
    Unknown = 999,
}

/// <summary>CUDA external memory handle kinds (CUexternalMemoryHandleType in cuda.h).</summary>
internal enum CuExternalMemoryHandleType
{
    OpaqueFd = 1,
    OpaqueWin32 = 2,
    OpaqueWin32Kmt = 3,
    D3D12Heap = 4,
    D3D12Resource = 5,
}

/// <summary>CUDA external semaphore handle kinds (CUexternalSemaphoreHandleType in cuda.h).</summary>
internal enum CuExternalSemaphoreHandleType
{
    OpaqueFd = 1,
    OpaqueWin32 = 2,
    OpaqueWin32Kmt = 3,
    D3D12Fence = 4,
    TimelineSemaphoreWin32 = 10,
}

/// <summary>Flags for <see cref="CuExternalMemoryHandleDesc"/>.</summary>
[Flags]
internal enum CuExternalMemoryFlags : uint
{
    None = 0,

    /// <summary>CUDA_EXTERNAL_MEMORY_DEDICATED (required for D3D12 committed resources, 0 for D3D12 heaps).</summary>
    Dedicated = 0x1,
}

/// <summary>
/// CUDA_EXTERNAL_MEMORY_HANDLE_DESC (cuda.h, Win64 ABI: 104 bytes, 8-byte aligned).
/// Accepts either a Win32 NT handle (<see cref="Win32Handle"/>) or a UTF-16 object name pointer (<see cref="Win32Name"/>).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = ExpectedSize)]
internal unsafe struct CuExternalMemoryHandleDesc
{
    public const int ExpectedSize = 104;

    [FieldOffset(0)] public CuExternalMemoryHandleType Type;
    [FieldOffset(8)] public nint Win32Handle;
    [FieldOffset(16)] public nint Win32Name;
    [FieldOffset(24)] public ulong Size;
    [FieldOffset(32)] public uint Flags;
    [FieldOffset(36)] public fixed uint Reserved[16];
}

/// <summary>CUDA_EXTERNAL_MEMORY_BUFFER_DESC (cuda.h, Win64 ABI: 88 bytes, 8-byte aligned).</summary>
[StructLayout(LayoutKind.Explicit, Size = ExpectedSize)]
internal unsafe struct CuExternalMemoryBufferDesc
{
    public const int ExpectedSize = 88;

    [FieldOffset(0)] public ulong Offset;
    [FieldOffset(8)] public ulong Size;
    [FieldOffset(16)] public uint Flags;
    [FieldOffset(20)] public fixed uint Reserved[16];
}

/// <summary>CUDA_EXTERNAL_SEMAPHORE_HANDLE_DESC (cuda.h, Win64 ABI: 96 bytes, 8-byte aligned).</summary>
[StructLayout(LayoutKind.Explicit, Size = ExpectedSize)]
internal unsafe struct CuExternalSemaphoreHandleDesc
{
    public const int ExpectedSize = 96;

    [FieldOffset(0)] public CuExternalSemaphoreHandleType Type;
    [FieldOffset(8)] public nint Win32Handle;
    [FieldOffset(16)] public nint Win32Name;
    [FieldOffset(24)] public uint Flags;
    [FieldOffset(28)] public fixed uint Reserved[16];
}

/// <summary>CUDA_EXTERNAL_SEMAPHORE_WAIT_PARAMS (cuda.h, Win64 ABI: 144 bytes, 8-byte aligned).</summary>
[StructLayout(LayoutKind.Explicit, Size = ExpectedSize)]
internal unsafe struct CuExternalSemaphoreWaitParams
{
    public const int ExpectedSize = 144;

    [FieldOffset(0)] public ulong FenceValue;
    [FieldOffset(8)] public ulong NvSciSyncReserved;
    [FieldOffset(16)] public ulong KeyedMutexKey;
    [FieldOffset(24)] public uint KeyedMutexTimeoutMs;
    [FieldOffset(32)] public fixed uint ParamsReserved[10];
    [FieldOffset(72)] public uint Flags;
    [FieldOffset(76)] public fixed uint Reserved[16];
}

/// <summary>CUDA_EXTERNAL_SEMAPHORE_SIGNAL_PARAMS (cuda.h, Win64 ABI: 144 bytes, 8-byte aligned).</summary>
[StructLayout(LayoutKind.Explicit, Size = ExpectedSize)]
internal unsafe struct CuExternalSemaphoreSignalParams
{
    public const int ExpectedSize = 144;

    [FieldOffset(0)] public ulong FenceValue;
    [FieldOffset(8)] public ulong NvSciSyncReserved;
    [FieldOffset(16)] public ulong KeyedMutexKey;
    [FieldOffset(24)] public fixed uint ParamsReserved[12];
    [FieldOffset(72)] public uint Flags;
    [FieldOffset(76)] public fixed uint Reserved[16];
}

/// <summary>Exception thrown when a CUDA Driver API interop call returns a non-Success <see cref="CuResult"/>.</summary>
internal sealed class CudaInteropException(string operation, CuResult result)
    : InvalidOperationException($"{operation} failed with CUDA error {result} ({(int)result}).")
{
    public CuResult Result { get; } = result;
}

/// <summary>
/// P/Invoke wrapper over nvcuda.dll external memory and external semaphore interop for zero-copy DX12 shared-handle exchange.
/// </summary>
internal static unsafe partial class CudaDx12Interop
{
    private const string NvCuda = "nvcuda.dll";
    private const uint CuStreamNonBlocking = 0x1;
    private const uint CuCtxSchedBlockingSync = 0x4;

    private static readonly Lock ProbeGate = new();
    private static bool? _driverAvailable;

    /// <summary>True when nvcuda.dll can be loaded on this machine and exports cuImportExternalMemory and cuImportExternalSemaphore.</summary>
    public static bool IsDriverAvailable
    {
        get
        {
            lock (ProbeGate)
            {
                if (_driverAvailable is { } cached)
                    return cached;

                var available = NativeLibrary.TryLoad(NvCuda, out var lib)
                    && NativeLibrary.TryGetExport(lib, "cuInit", out _)
                    && NativeLibrary.TryGetExport(lib, "cuImportExternalMemory", out _)
                    && NativeLibrary.TryGetExport(lib, "cuImportExternalSemaphore", out _);
                _driverAvailable = available;
                return available;
            }
        }
    }

    /// <summary>Builds a descriptor for importing a D3D12 shared heap (NT handle or named handle) into CUDA.</summary>
    public static CuExternalMemoryHandleDesc BuildHeapDescriptor(nint win32Handle, nint win32Name, ulong sizeBytes) => new()
    {
        Type = CuExternalMemoryHandleType.D3D12Heap,
        Win32Handle = win32Handle,
        Win32Name = win32Name,
        Size = sizeBytes,
        Flags = (uint)CuExternalMemoryFlags.None,
    };

    /// <summary>Builds a descriptor for importing a D3D12 committed resource (NT handle or named handle) into CUDA.</summary>
    public static CuExternalMemoryHandleDesc BuildResourceDescriptor(nint win32Handle, nint win32Name, ulong sizeBytes, bool dedicated = true) => new()
    {
        Type = CuExternalMemoryHandleType.D3D12Resource,
        Win32Handle = win32Handle,
        Win32Name = win32Name,
        Size = sizeBytes,
        Flags = dedicated ? (uint)CuExternalMemoryFlags.Dedicated : (uint)CuExternalMemoryFlags.None,
    };

    /// <summary>Builds a sub-allocation buffer mapping descriptor over an imported CUDA external memory object.</summary>
    public static CuExternalMemoryBufferDesc BuildBufferDescriptor(ulong offsetBytes, ulong sizeBytes) => new()
    {
        Offset = offsetBytes,
        Size = sizeBytes,
        Flags = 0,
    };

    /// <summary>Builds a descriptor for importing a D3D12 shared timeline fence (NT handle or named handle) into CUDA.</summary>
    public static CuExternalSemaphoreHandleDesc BuildFenceDescriptor(nint win32Handle, nint win32Name) => new()
    {
        Type = CuExternalSemaphoreHandleType.D3D12Fence,
        Win32Handle = win32Handle,
        Win32Name = win32Name,
        Flags = 0,
    };

    /// <summary>Builds wait parameters targeting a D3D12 timeline fence value.</summary>
    public static CuExternalSemaphoreWaitParams BuildFenceWaitParams(ulong fenceValue) => new()
    {
        FenceValue = fenceValue,
        Flags = 0,
    };

    /// <summary>Builds signal parameters targeting a D3D12 timeline fence value.</summary>
    public static CuExternalSemaphoreSignalParams BuildFenceSignalParams(ulong fenceValue) => new()
    {
        FenceValue = fenceValue,
        Flags = 0,
    };

    /// <summary>Packs an 8-byte Windows LUID buffer from <c>cuDeviceGetLuid</c> into the signed 64-bit LUID HandPeg uses.</summary>
    public static long PackLuid(ReadOnlySpan<byte> luidBytes)
    {
        if (luidBytes.Length < 8)
            throw new ArgumentException("A Windows LUID is 8 bytes.", nameof(luidBytes));
        return MemoryMarshal.Read<long>(luidBytes);
    }

    /// <summary>
    /// Initializes CUDA and opens a context + non-blocking stream on the NVIDIA GPU matching <paramref name="adapterLuid"/>
    /// (or device 0 when <paramref name="adapterLuid"/> is 0). Returns false with a fallback reason when unavailable.
    /// </summary>
    public static bool TryCreateForLuid(long adapterLuid, out CudaDx12DeviceContext? context, out string reason)
    {
        context = null;
        if (!IsDriverAvailable)
        {
            reason = "NVIDIA CUDA driver (nvcuda.dll) is not available on this machine.";
            return false;
        }

        var init = cuInit(0);
        if (init != CuResult.Success)
        {
            reason = $"cuInit failed ({init}).";
            return false;
        }

        var countResult = cuDeviceGetCount(out var count);
        if (countResult != CuResult.Success || count <= 0)
        {
            reason = "No CUDA-capable NVIDIA device detected.";
            return false;
        }

        var chosen = -1;
        var resolvedLuid = 0L;
        Span<byte> luidBuf = stackalloc byte[8];
        for (var i = 0; i < count; i++)
        {
            if (cuDeviceGet(out var device, i) != CuResult.Success)
                continue;
            fixed (byte* pLuid = luidBuf)
            {
                if (cuDeviceGetLuid(pLuid, out _, device) != CuResult.Success)
                    continue;
            }

            var luid = PackLuid(luidBuf);
            if (adapterLuid == 0 || luid == adapterLuid)
            {
                chosen = device;
                resolvedLuid = luid;
                break;
            }
        }

        if (chosen < 0)
        {
            reason = $"No CUDA device matches DXGI adapter LUID 0x{adapterLuid:X}.";
            return false;
        }

        var ctxResult = cuCtxCreate_v2(out var cuCtx, CuCtxSchedBlockingSync, chosen);
        if (ctxResult != CuResult.Success)
        {
            reason = $"cuCtxCreate_v2 failed ({ctxResult}).";
            return false;
        }

        var streamResult = cuStreamCreate(out var stream, CuStreamNonBlocking);
        if (streamResult != CuResult.Success)
        {
            _ = cuCtxDestroy_v2(cuCtx);
            reason = $"cuStreamCreate failed ({streamResult}).";
            return false;
        }

        _ = cuDriverGetVersion(out var driverVersion);
        context = new CudaDx12DeviceContext(chosen, resolvedLuid, driverVersion, cuCtx, stream);
        reason = $"CUDA DX12 interop ready on device {chosen} (LUID 0x{resolvedLuid:X}, driver {driverVersion}).";
        return true;
    }

    internal static void Check(string operation, CuResult result)
    {
        if (result != CuResult.Success)
            throw new CudaInteropException(operation, result);
    }

    // ----- Native CUDA Driver API P/Invoke (nvcuda.dll) -----

    [LibraryImport(NvCuda, EntryPoint = "cuInit")]
    internal static partial CuResult cuInit(uint flags);

    [LibraryImport(NvCuda, EntryPoint = "cuDriverGetVersion")]
    internal static partial CuResult cuDriverGetVersion(out int driverVersion);

    [LibraryImport(NvCuda, EntryPoint = "cuDeviceGetCount")]
    internal static partial CuResult cuDeviceGetCount(out int count);

    [LibraryImport(NvCuda, EntryPoint = "cuDeviceGet")]
    internal static partial CuResult cuDeviceGet(out int device, int ordinal);

    [LibraryImport(NvCuda, EntryPoint = "cuDeviceGetLuid")]
    internal static partial CuResult cuDeviceGetLuid(byte* luid, out uint deviceNodeMask, int device);

    [LibraryImport(NvCuda, EntryPoint = "cuCtxCreate_v2")]
    internal static partial CuResult cuCtxCreate_v2(out nint ctx, uint flags, int device);

    [LibraryImport(NvCuda, EntryPoint = "cuCtxDestroy_v2")]
    internal static partial CuResult cuCtxDestroy_v2(nint ctx);

    [LibraryImport(NvCuda, EntryPoint = "cuCtxPushCurrent_v2")]
    internal static partial CuResult cuCtxPushCurrent_v2(nint ctx);

    [LibraryImport(NvCuda, EntryPoint = "cuCtxPopCurrent_v2")]
    internal static partial CuResult cuCtxPopCurrent_v2(out nint ctx);

    [LibraryImport(NvCuda, EntryPoint = "cuStreamCreate")]
    internal static partial CuResult cuStreamCreate(out nint stream, uint flags);

    [LibraryImport(NvCuda, EntryPoint = "cuStreamDestroy_v2")]
    internal static partial CuResult cuStreamDestroy_v2(nint stream);

    [LibraryImport(NvCuda, EntryPoint = "cuStreamSynchronize")]
    internal static partial CuResult cuStreamSynchronize(nint stream);

    [LibraryImport(NvCuda, EntryPoint = "cuImportExternalMemory")]
    internal static partial CuResult cuImportExternalMemory(out nint extMem, CuExternalMemoryHandleDesc* memHandleDesc);

    [LibraryImport(NvCuda, EntryPoint = "cuExternalMemoryGetMappedBuffer")]
    internal static partial CuResult cuExternalMemoryGetMappedBuffer(out ulong devPtr, nint extMem, CuExternalMemoryBufferDesc* bufferDesc);

    [LibraryImport(NvCuda, EntryPoint = "cuDestroyExternalMemory")]
    internal static partial CuResult cuDestroyExternalMemory(nint extMem);

    [LibraryImport(NvCuda, EntryPoint = "cuImportExternalSemaphore")]
    internal static partial CuResult cuImportExternalSemaphore(out nint extSem, CuExternalSemaphoreHandleDesc* semHandleDesc);

    [LibraryImport(NvCuda, EntryPoint = "cuWaitExternalSemaphoresAsync")]
    internal static partial CuResult cuWaitExternalSemaphoresAsync(nint* extSemArray, CuExternalSemaphoreWaitParams* paramsArray, uint numExtSems, nint stream);

    [LibraryImport(NvCuda, EntryPoint = "cuSignalExternalSemaphoresAsync")]
    internal static partial CuResult cuSignalExternalSemaphoresAsync(nint* extSemArray, CuExternalSemaphoreSignalParams* paramsArray, uint numExtSems, nint stream);

    [LibraryImport(NvCuda, EntryPoint = "cuDestroyExternalSemaphore")]
    internal static partial CuResult cuDestroyExternalSemaphore(nint extSem);
}

/// <summary>Owned CUDA context + stream bound to a DX12 adapter LUID for zero-copy external memory/semaphore interop.</summary>
internal sealed unsafe class CudaDx12DeviceContext : IDisposable
{
    private nint _context;
    private nint _stream;

    internal CudaDx12DeviceContext(int deviceOrdinal, long adapterLuid, int driverVersion, nint context, nint stream) =>
        (DeviceOrdinal, AdapterLuid, DriverVersion, _context, _stream) = (deviceOrdinal, adapterLuid, driverVersion, context, stream);

    public int DeviceOrdinal { get; }
    public long AdapterLuid { get; }
    public int DriverVersion { get; }
    public nint ContextHandle => _context;
    public nint StreamHandle => _stream;

    /// <summary>Imports a DX12 shared heap via its NT handle.</summary>
    public CudaExternalMemory ImportD3D12Heap(nint ntHandle, ulong sizeBytes)
    {
        EnsureAlive();
        if (ntHandle == 0 || sizeBytes == 0)
            throw new ArgumentException("A non-null NT handle and positive heap size are required.");
        var desc = CudaDx12Interop.BuildHeapDescriptor(ntHandle, 0, sizeBytes);
        return ImportMemory(desc);
    }

    /// <summary>Imports a named DX12 shared heap (e.g. <see cref="CompositorProtocol.AiRingHeap"/>).</summary>
    public CudaExternalMemory ImportNamedD3D12Heap(string sharedName, ulong sizeBytes)
    {
        EnsureAlive();
        if (string.IsNullOrWhiteSpace(sharedName) || sizeBytes == 0)
            throw new ArgumentException("A shared heap name and positive size are required.");
        fixed (char* namePtr = sharedName)
            return ImportMemory(CudaDx12Interop.BuildHeapDescriptor(0, (nint)namePtr, sizeBytes));
    }

    /// <summary>Imports a DX12 committed resource via its NT handle.</summary>
    public CudaExternalMemory ImportD3D12Resource(nint ntHandle, ulong sizeBytes, bool dedicated = true)
    {
        EnsureAlive();
        if (ntHandle == 0 || sizeBytes == 0)
            throw new ArgumentException("A non-null NT handle and positive resource size are required.");
        return ImportMemory(CudaDx12Interop.BuildResourceDescriptor(ntHandle, 0, sizeBytes, dedicated));
    }

    /// <summary>Imports a DX12 shared timeline fence via its NT handle.</summary>
    public CudaExternalSemaphore ImportD3D12Fence(nint ntHandle)
    {
        EnsureAlive();
        if (ntHandle == 0)
            throw new ArgumentException("A non-null NT handle is required.", nameof(ntHandle));
        return ImportSemaphore(CudaDx12Interop.BuildFenceDescriptor(ntHandle, 0));
    }

    /// <summary>Imports a named DX12 shared timeline fence (e.g. <see cref="CompositorProtocol.AiInputFence"/>).</summary>
    public CudaExternalSemaphore ImportNamedD3D12Fence(string sharedName)
    {
        EnsureAlive();
        if (string.IsNullOrWhiteSpace(sharedName))
            throw new ArgumentException("A shared fence name is required.", nameof(sharedName));
        fixed (char* namePtr = sharedName)
            return ImportSemaphore(CudaDx12Interop.BuildFenceDescriptor(0, (nint)namePtr));
    }

    /// <summary>Waits on this context's CUDA stream until all queued work completes.</summary>
    public void SynchronizeStream()
    {
        EnsureAlive();
        CudaDx12Interop.Check("cuStreamSynchronize", CudaDx12Interop.cuStreamSynchronize(_stream));
    }

    private CudaExternalMemory ImportMemory(CuExternalMemoryHandleDesc desc)
    {
        CudaDx12Interop.Check("cuCtxPushCurrent_v2", CudaDx12Interop.cuCtxPushCurrent_v2(_context));
        try
        {
            CudaDx12Interop.Check("cuImportExternalMemory", CudaDx12Interop.cuImportExternalMemory(out var handle, &desc));
            return new CudaExternalMemory(handle, desc.Size);
        }
        finally
        {
            _ = CudaDx12Interop.cuCtxPopCurrent_v2(out _);
        }
    }

    private CudaExternalSemaphore ImportSemaphore(CuExternalSemaphoreHandleDesc desc)
    {
        CudaDx12Interop.Check("cuCtxPushCurrent_v2", CudaDx12Interop.cuCtxPushCurrent_v2(_context));
        try
        {
            CudaDx12Interop.Check("cuImportExternalSemaphore", CudaDx12Interop.cuImportExternalSemaphore(out var handle, &desc));
            return new CudaExternalSemaphore(handle);
        }
        finally
        {
            _ = CudaDx12Interop.cuCtxPopCurrent_v2(out _);
        }
    }

    private void EnsureAlive() => ObjectDisposedException.ThrowIf(_context == 0, this);

    public void Dispose()
    {
        if (_stream != 0)
        {
            _ = CudaDx12Interop.cuStreamDestroy_v2(_stream);
            _stream = 0;
        }

        if (_context != 0)
        {
            _ = CudaDx12Interop.cuCtxDestroy_v2(_context);
            _context = 0;
        }
    }
}

/// <summary>Owned CUDA external memory handle mapped from a DX12 shared heap or resource.</summary>
internal sealed unsafe class CudaExternalMemory : IDisposable
{
    private nint _handle;

    internal CudaExternalMemory(nint handle, ulong sizeBytes) => (_handle, SizeBytes) = (handle, sizeBytes);

    public nint Handle => _handle;
    public ulong SizeBytes { get; }

    /// <summary>Maps a device pointer slice [<paramref name="offsetBytes"/>, <paramref name="offsetBytes"/> + <paramref name="sizeBytes"/>).</summary>
    public ulong MapBuffer(ulong offsetBytes, ulong sizeBytes)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        if (sizeBytes == 0 || offsetBytes > SizeBytes || sizeBytes > SizeBytes - offsetBytes)
            throw new ArgumentOutOfRangeException(nameof(sizeBytes), "Mapped buffer range exceeds imported external memory size.");

        var desc = CudaDx12Interop.BuildBufferDescriptor(offsetBytes, sizeBytes);
        CudaDx12Interop.Check("cuExternalMemoryGetMappedBuffer", CudaDx12Interop.cuExternalMemoryGetMappedBuffer(out var devPtr, _handle, &desc));
        return devPtr;
    }

    public void Dispose()
    {
        if (_handle != 0)
        {
            _ = CudaDx12Interop.cuDestroyExternalMemory(_handle);
            _handle = 0;
        }
    }
}

/// <summary>Owned CUDA external semaphore handle imported from a DX12 shared timeline fence.</summary>
internal sealed unsafe class CudaExternalSemaphore : IDisposable
{
    private nint _handle;

    internal CudaExternalSemaphore(nint handle) => _handle = handle;

    public nint Handle => _handle;

    /// <summary>Enqueues a GPU-side wait for DX12 timeline fence value <paramref name="fenceValue"/> on <paramref name="stream"/>.</summary>
    public void WaitAsync(ulong fenceValue, nint stream)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        var sem = _handle;
        var wait = CudaDx12Interop.BuildFenceWaitParams(fenceValue);
        CudaDx12Interop.Check("cuWaitExternalSemaphoresAsync", CudaDx12Interop.cuWaitExternalSemaphoresAsync(&sem, &wait, 1, stream));
    }

    /// <summary>Enqueues a GPU-side signal of DX12 timeline fence value <paramref name="fenceValue"/> on <paramref name="stream"/>.</summary>
    public void SignalAsync(ulong fenceValue, nint stream)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        var sem = _handle;
        var signal = CudaDx12Interop.BuildFenceSignalParams(fenceValue);
        CudaDx12Interop.Check("cuSignalExternalSemaphoresAsync", CudaDx12Interop.cuSignalExternalSemaphoresAsync(&sem, &signal, 1, stream));
    }

    public void Dispose()
    {
        if (_handle != 0)
        {
            _ = CudaDx12Interop.cuDestroyExternalSemaphore(_handle);
            _handle = 0;
        }
    }
}

/// <summary>
/// Zero-copy binding of the compositor's shared <see cref="AiRingLayout"/> heap and input/output timeline fences onto a CUDA stream.
/// </summary>
internal sealed class CudaDx12RingBinding : IDisposable
{
    private readonly CudaDx12DeviceContext _context;
    private readonly CudaExternalMemory _heap;
    private readonly CudaExternalSemaphore _inputFence;
    private readonly CudaExternalSemaphore _outputFence;
    private readonly ulong[] _slotPointers;

    private CudaDx12RingBinding(
        CudaDx12DeviceContext context,
        AiRingLayout layout,
        CudaExternalMemory heap,
        CudaExternalSemaphore inputFence,
        CudaExternalSemaphore outputFence,
        ulong[] slotPointers) =>
        (_context, Layout, _heap, _inputFence, _outputFence, _slotPointers) = (context, layout, heap, inputFence, outputFence, slotPointers);

    public AiRingLayout Layout { get; }

    /// <summary>Opens the compositor's named AI ring heap and timeline fences directly into CUDA with zero CPU copy.</summary>
    public static CudaDx12RingBinding OpenNamed(
        CudaDx12DeviceContext context,
        string heapName,
        string inputFenceName,
        string outputFenceName,
        AiRingLayout layout)
    {
        CudaExternalMemory? heap = null;
        CudaExternalSemaphore? input = null;
        CudaExternalSemaphore? output = null;
        try
        {
            heap = context.ImportNamedD3D12Heap(heapName, layout.HeapBytes);
            input = context.ImportNamedD3D12Fence(inputFenceName);
            output = context.ImportNamedD3D12Fence(outputFenceName);
            var pointers = new ulong[CompositorProtocol.AiRingSlots];
            for (var slot = 0; slot < pointers.Length; slot++)
                pointers[slot] = heap.MapBuffer(layout.InputOffset(slot), layout.SlotBytes);
            return new CudaDx12RingBinding(context, layout, heap, input, output, pointers);
        }
        catch
        {
            output?.Dispose();
            input?.Dispose();
            heap?.Dispose();
            throw;
        }
    }

    /// <summary>CUDA device pointer for slot <c>AiRingLayout.SlotOf(frame)</c>.</summary>
    public ulong SlotDevicePointer(ulong frame) => _slotPointers[AiRingLayout.SlotOf(frame)];

    /// <summary>GPU-waits for the compositor's input fence on this context's CUDA stream.</summary>
    public void WaitInput(ulong frame) => _inputFence.WaitAsync(frame, _context.StreamHandle);

    /// <summary>GPU-signals the compositor's output fence on this context's CUDA stream.</summary>
    public void SignalOutput(ulong frame) => _outputFence.SignalAsync(frame, _context.StreamHandle);

    public void Dispose()
    {
        _outputFence.Dispose();
        _inputFence.Dispose();
        _heap.Dispose();
    }
}
