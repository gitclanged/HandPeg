using System.IO;
using System.Runtime.InteropServices;

namespace HandPegApp.Compositor.Native;

// ----- DirectStorage (dstorage.h 1.4.0) -----
//
// dstorage.dll and dstoragecore.dll ship beside HandPeg.dll (HandPegApp.csproj, Microsoft.Direct3D.DirectStorage). The DLL is loaded on
// first use only (never before Frame 1: the worker's streamer starts after its first composite and the editor's pack writer runs on a
// background lane), by full path so the program's own copy is the one Windows maps. Raw vtables like Com.cs: IUnknown 0-2, then each
// interface's methods in declaration order (dstorage.h).

/// <summary>DSTORAGE_* constants.</summary>
internal static class DStorage
{
    public const ulong SourceFile = 0, SourceMemory = 1;
    public const ulong DestinationMemory = 0, DestinationBuffer = 1, DestinationTextureRegion = 2, DestinationMultipleSubresources = 3;
    public const byte CompressionNone = 0, CompressionGDeflate = 1;
    public const sbyte PriorityLow = -1, PriorityNormal = 0, PriorityHigh = 1;
    public const ushort MinQueueCapacity = 0x80, MaxQueueCapacity = 0x2000;

    /// <summary>DSTORAGE_COMPRESSION_SUPPORT bits (IDStorageQueue2::GetCompressionSupport).</summary>
    public const uint SupportGpuOptimized = 0x1, SupportGpuFallback = 0x2, SupportCpuFallback = 0x4, SupportUsesComputeQueue = 0x8, SupportUsesCopyQueue = 0x10;

    /// <summary>DSTORAGE_COMPRESSION (IDStorageCompressionCodec::CompressBuffer).</summary>
    public const int CompressFastest = -1, CompressDefault = 0, CompressBestRatio = 1;

    /// <summary>DSTORAGE_STAGING_BUFFER_SIZE_32MB: the default staging buffer, the largest single request a queue takes unless raised.</summary>
    public const uint DefaultStagingBytes = 32u << 20;
}

/// <summary>The DirectStorage interface ids (dstorage.h DECLARE_INTERFACE_IID_).</summary>
internal static class DStorageIid
{
    public static readonly Guid Factory = new("6924ea0c-c3cd-4826-b10a-f64f4ed927c1");
    public static readonly Guid File = new("5de95e7b-955a-4868-a73c-243b29f4b8da");
    public static readonly Guid StatusArray = new("82397587-7cd5-453b-a02e-31379bd64656");
    public static readonly Guid Queue = new("cfdbd83f-9e06-4fda-8ea5-69042137f49b");
    public static readonly Guid Queue2 = new("b1c9d643-3a49-44a2-b46f-653649470d18");
    public static readonly Guid CompressionCodec = new("84ef5121-9b43-4d03-b5c1-cc34606b262d");
}

/// <summary>DSTORAGE_QUEUE_DESC (32 bytes on 64-bit Windows).</summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
internal unsafe struct DStorageQueueDesc
{
    [FieldOffset(0)] public ulong SourceType;
    [FieldOffset(8)] public ushort Capacity;
    [FieldOffset(10)] public sbyte Priority;
    [FieldOffset(16)] public byte* Name;
    [FieldOffset(24)] public nint Device;
}

/// <summary>
/// DSTORAGE_REQUEST (104 bytes): Options (CompressionFormat : 8, GaclTransformType : 8, Reserved1[6], then one UINT64 of SourceType : 1,
/// DestinationType : 7), the Source union (File: IDStorageFile*, Offset, Size), the Destination union (Buffer: resource, offset, size;
/// MultipleSubresources: resource, first subresource; Memory: pointer, size), UncompressedSize, CancellationTag, Name.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 104)]
internal unsafe struct DStorageRequest
{
    [FieldOffset(0)] public byte CompressionFormat;
    [FieldOffset(1)] public byte GaclTransform;
    [FieldOffset(8)] public ulong SourceAndDestination;

    [FieldOffset(16)] public nint SourceFile;
    [FieldOffset(24)] public ulong SourceOffset;
    [FieldOffset(32)] public uint SourceSize;

    [FieldOffset(40)] public nint DestinationResource;
    [FieldOffset(48)] public ulong DestinationBufferOffset;
    [FieldOffset(48)] public uint DestinationFirstSubresource;
    [FieldOffset(56)] public uint DestinationBufferSize;

    [FieldOffset(40)] public void* DestinationMemory;
    [FieldOffset(48)] public uint DestinationMemorySize;

    [FieldOffset(80)] public uint UncompressedSize;
    [FieldOffset(88)] public ulong CancellationTag;
    [FieldOffset(96)] public byte* Name;

    /// <summary>The Options bitfield word: SourceType in bit 0, DestinationType in bits 1-7.</summary>
    public static ulong Kinds(ulong source, ulong destination) => (source & 1) | ((destination & 0x7F) << 1);
}

/// <summary>Raw calls into dstorage.dll's factory, queues, files, status arrays and the GDeflate codec.</summary>
internal static unsafe class DirectStorageApi
{
    public const string Library = "dstorage.dll";

    private static readonly object Gate = new();
    private static nint _module;
    private static bool _tried;
    private static delegate* unmanaged<Guid*, nint*, int> _getFactory;
    private static delegate* unmanaged<byte, uint, Guid*, nint*, int> _createCodec;

    /// <summary>Why the library is not usable (empty when it is, or before the first <see cref="Load"/>).</summary>
    public static string Problem { get; private set; } = "";

    /// <summary>Loads dstorage.dll from beside the program (once); false when it is missing or lacks the exports.</summary>
    public static bool Load()
    {
        lock (Gate)
        {
            if (_tried)
                return _module != 0;
            _tried = true;
            var path = Path.Combine(AppContext.BaseDirectory, Library);
            if (!File.Exists(path) || !NativeLibrary.TryLoad(path, out _module))
            {
                (_module, Problem) = (0, Library + " is not beside the program");
                return false;
            }

            if (!NativeLibrary.TryGetExport(_module, "DStorageGetFactory", out var factory) ||
                !NativeLibrary.TryGetExport(_module, "DStorageCreateCompressionCodec", out var codec))
            {
                NativeLibrary.Free(_module);
                (_module, Problem) = (0, Library + " lacks DStorageGetFactory or DStorageCreateCompressionCodec");
                return false;
            }

            _getFactory = (delegate* unmanaged<Guid*, nint*, int>)factory;
            _createCodec = (delegate* unmanaged<byte, uint, Guid*, nint*, int>)codec;
            return true;
        }
    }

    /// <summary>DStorageGetFactory (IDStorageFactory); 0 with the HRESULT in <paramref name="hresult"/> when it fails.</summary>
    public static nint GetFactory(out int hresult)
    {
        hresult = Com.Unsupported;
        if (!Load())
            return 0;
        nint factory = 0;
        var id = DStorageIid.Factory;
        hresult = _getFactory(&id, &factory);
        return hresult < 0 ? 0 : factory;
    }

    /// <summary>DStorageCreateCompressionCodec (GDeflate on the CPU: packs written, or read where the GPU path is off); 0 when unavailable.</summary>
    public static nint CreateCodec(byte format, uint threads)
    {
        if (!Load())
            return 0;
        nint codec = 0;
        var id = DStorageIid.CompressionCodec;
        return _createCodec(format, threads, &id, &codec) < 0 ? 0 : codec;
    }

    // ----- IDStorageFactory: CreateQueue 3, OpenFile 4, CreateStatusArray 5, SetDebugFlags 6, SetStagingBufferSize 7 -----

    public static int CreateQueue(nint factory, in DStorageQueueDesc desc, out nint queue)
    {
        nint made = 0;
        var id = DStorageIid.Queue;
        int hr;
        fixed (DStorageQueueDesc* d = &desc)
            hr = ((delegate* unmanaged<nint, DStorageQueueDesc*, Guid*, nint*, int>)Com.Table(factory)[IDStorageFactorySlot.CreateQueue])(factory, d, &id, &made);
        queue = hr < 0 ? 0 : made;
        return hr;
    }

    public static int OpenFile(nint factory, string path, out nint file)
    {
        nint made = 0;
        var id = DStorageIid.File;
        int hr;
        fixed (char* p = path)
            hr = ((delegate* unmanaged<nint, char*, Guid*, nint*, int>)Com.Table(factory)[IDStorageFactorySlot.OpenFile])(factory, p, &id, &made);
        file = hr < 0 ? 0 : made;
        return hr;
    }

    public static int CreateStatusArray(nint factory, uint capacity, out nint array)
    {
        nint made = 0;
        var id = DStorageIid.StatusArray;
        var hr = ((delegate* unmanaged<nint, uint, byte*, Guid*, nint*, int>)Com.Table(factory)[IDStorageFactorySlot.CreateStatusArray])(factory, capacity, null, &id, &made);
        array = hr < 0 ? 0 : made;
        return hr;
    }

    public static int SetStagingBufferSize(nint factory, uint bytes) => ((delegate* unmanaged<nint, uint, int>)Com.Table(factory)[IDStorageFactorySlot.SetStagingBufferSize])(factory, bytes);

    // ----- IDStorageQueue: EnqueueRequest 3, EnqueueStatus 4, EnqueueSignal 5, Submit 6, CancelRequestsWithTag 7, Close 8,
    //       GetErrorEvent 9, RetrieveErrorRecord 10, Query 11; IDStorageQueue1 EnqueueSetEvent 12; IDStorageQueue2 GetCompressionSupport 13 -----

    public static void EnqueueRequest(nint queue, DStorageRequest* request) =>
        ((delegate* unmanaged<nint, DStorageRequest*, void>)Com.Table(queue)[IDStorageQueueSlot.EnqueueRequest])(queue, request);

    public static void EnqueueStatus(nint queue, nint statusArray, uint index) =>
        ((delegate* unmanaged<nint, nint, uint, void>)Com.Table(queue)[IDStorageQueueSlot.EnqueueStatus])(queue, statusArray, index);

    public static void EnqueueSignal(nint queue, nint fence, ulong value) =>
        ((delegate* unmanaged<nint, nint, ulong, void>)Com.Table(queue)[IDStorageQueueSlot.EnqueueSignal])(queue, fence, value);

    public static void Submit(nint queue) => ((delegate* unmanaged<nint, void>)Com.Table(queue)[IDStorageQueueSlot.Submit])(queue);

    public static void CancelRequestsWithTag(nint queue, ulong mask, ulong value) =>
        ((delegate* unmanaged<nint, ulong, ulong, void>)Com.Table(queue)[IDStorageQueueSlot.CancelRequestsWithTag])(queue, mask, value);

    public static void Close(nint queue) => ((delegate* unmanaged<nint, void>)Com.Table(queue)[IDStorageQueueSlot.Close])(queue);

    /// <summary>The queue's failure count and first failure's HRESULT (RetrieveErrorRecord; 0, 0 when nothing failed).</summary>
    public static (uint Failures, int FirstResult) ErrorRecord(nint queue)
    {
        // DSTORAGE_ERROR_RECORD is FailureCount, then DSTORAGE_ERROR_FIRST_FAILURE (HRESULT first): read into ample room (it is < 1 KB).
        var record = stackalloc byte[2048];
        new Span<byte>(record, 2048).Clear();
        ((delegate* unmanaged<nint, byte*, void>)Com.Table(queue)[IDStorageQueueSlot.RetrieveErrorRecord])(queue, record);
        return (*(uint*)record, *(int*)(record + 4));
    }

    /// <summary>IDStorageQueue2::GetCompressionSupport (0 when the queue has no IDStorageQueue2).</summary>
    public static uint CompressionSupport(nint queue, byte format)
    {
        var queue2 = Com.Query(queue, DStorageIid.Queue2);
        if (queue2 == 0)
            return 0;
        try
        {
            return ((delegate* unmanaged<nint, byte, uint>)Com.Table(queue2)[IDStorageQueueSlot.GetCompressionSupport])(queue2, format);
        }
        finally
        {
            Com.Release(ref queue2);
        }
    }

    // ----- IDStorageStatusArray: IsComplete 3 (C++ bool), GetHResult 4; IDStorageFile: Close 3 -----

    public static bool IsComplete(nint statusArray, uint index) => ((delegate* unmanaged<nint, uint, byte>)Com.Table(statusArray)[IDStorageStatusArraySlot.IsComplete])(statusArray, index) != 0;

    public static int GetHResult(nint statusArray, uint index) => ((delegate* unmanaged<nint, uint, int>)Com.Table(statusArray)[IDStorageStatusArraySlot.GetHResult])(statusArray, index);

    public static void CloseFile(nint file) => ((delegate* unmanaged<nint, void>)Com.Table(file)[IDStorageFileSlot.Close])(file);

    // ----- IDStorageCompressionCodec: CompressBuffer 3, DecompressBuffer 4, CompressBufferBound 5 -----

    public static int Compress(nint codec, ReadOnlySpan<byte> source, Span<byte> destination, int setting, out int written)
    {
        nuint made = 0;
        int hr;
        fixed (byte* s = source)
        fixed (byte* d = destination)
            hr = ((delegate* unmanaged<nint, byte*, nuint, int, byte*, nuint, nuint*, int>)Com.Table(codec)[IDStorageCompressionCodecSlot.CompressBuffer])(codec, s, (nuint)source.Length, setting, d, (nuint)destination.Length, &made);
        written = hr < 0 ? 0 : (int)made;
        return hr;
    }

    public static int Decompress(nint codec, ReadOnlySpan<byte> source, Span<byte> destination, out int written)
    {
        nuint made = 0;
        int hr;
        fixed (byte* s = source)
        fixed (byte* d = destination)
            hr = ((delegate* unmanaged<nint, byte*, nuint, byte*, nuint, nuint*, int>)Com.Table(codec)[IDStorageCompressionCodecSlot.DecompressBuffer])(codec, s, (nuint)source.Length, d, (nuint)destination.Length, &made);
        written = hr < 0 ? 0 : (int)made;
        return hr;
    }

    public static long CompressBound(nint codec, long bytes) => (long)((delegate* unmanaged<nint, nuint, nuint>)Com.Table(codec)[IDStorageCompressionCodecSlot.CompressBufferBound])(codec, (nuint)bytes);

    /// <summary>Layout guard for the request and queue descriptions (64-bit Windows only: x64 and ARM64).</summary>
    public static bool LayoutHolds() =>
        sizeof(DStorageRequest) == 104 && sizeof(DStorageQueueDesc) == 32 && Marshal.OffsetOf<DStorageRequest>(nameof(DStorageRequest.CancellationTag)) == 88;
}
