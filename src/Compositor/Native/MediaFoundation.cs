using System.Runtime.InteropServices;

namespace HandPegApp.Compositor.Native;

// ----- Media Foundation: Source Reader (demux for the native D3D12 Video decoder, CPU decode otherwise) and MFTs -----

internal static class MfGuids
{
    public static readonly Guid EnableHardwareTransforms = new("a634a91c-822b-41b9-a494-4de4643612b0");
    public static readonly Guid DisableDxva = new("aa456cfd-3943-4a1e-a77d-1838c0ea2e35");
    public static readonly Guid EnableAdvancedVideoProcessing = new("0f81da2c-b537-4672-a8b2-a681b17307a3");
    public static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    public static readonly Guid YuvMatrix = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    public static readonly Guid NominalRange = new("c21b8ee5-b956-4071-8daf-325edf5cab11");
    public static readonly Guid TransferFunction = new("5fb0fce9-be5c-4935-a811-ec838f8eed93");
    public static readonly Guid MinimumDisplayAperture = new("d7388766-18fe-48c6-a177-ee894867c8c4");
    public static readonly Guid CleanPoint = new("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");
    public static readonly Guid Duration = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    public static readonly Guid Video = new("73646976-0000-0010-8000-00aa00389b71");
    public static readonly Guid Nv12 = new("3231564e-0000-0010-8000-00aa00389b71");
    public static readonly Guid P010 = new("30313050-0000-0010-8000-00aa00389b71");
    public static readonly Guid H264 = new("34363248-0000-0010-8000-00aa00389b71");
    public static readonly Guid Hevc = new("43564548-0000-0010-8000-00aa00389b71");
    public static readonly Guid Av1 = new("31305641-0000-0010-8000-00aa00389b71");
    public static readonly Guid Vp9 = new("30395056-0000-0010-8000-00aa00389b71");
    public static readonly Guid VideoEncoderCategory = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
    public static readonly Guid VideoDecoderCategory = new("d6c02d4b-6833-45b4-971a-05a4b04bab91");
    public static readonly Guid EnumAdapterLuid = new("1d39518c-e220-4da8-a07f-ba172552d6b1");
    public static readonly Guid FriendlyName = new("314ffbae-5b41-4c95-9c19-4e7d586face3");
}

/// <summary>MFVideoArea: 16.16 fixed-point offsets and size.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MfVideoArea
{
    public ushort OffsetXFract;
    public short OffsetX;
    public ushort OffsetYFract;
    public short OffsetY;
    public int Width, Height;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MftRegisterTypeInfo
{
    public Guid MajorType, Subtype;
}

/// <summary>A PROPVARIANT holding a 64-bit integer (24 bytes on 64-bit Windows).</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PropVariant
{
    [FieldOffset(0)] public ushort Type;
    [FieldOffset(8)] public long Value;

    public const ushort I8 = 20, UI8 = 21;
}

internal static unsafe partial class Mf
{
    public const uint Version = 0x00020070;
    public const uint StartupNoSocket = 1;
    public const uint FirstVideoStream = 0xFFFFFFFC, AllStreams = 0xFFFFFFFE, MediaSource = 0xFFFFFFFF;
    public const uint ReaderError = 0x1, ReaderEndOfStream = 0x2, ReaderNewStream = 0x4, ReaderCurrentMediaTypeChanged = 0x20, ReaderStreamTick = 0x100;
    public const uint EnumHardware = 0x4, EnumSortAndFilter = 0x40;

    /// <summary>MFT_ENUM_FLAG_ALL (sync, async, hardware, field-of-use, local, transcode-only): every transform kind.</summary>
    public const uint EnumAll = 0x3F;

    [LibraryImport("mfplat.dll")]
    public static partial int MFStartup(uint version, uint flags);

    [LibraryImport("mfplat.dll")]
    public static partial int MFShutdown();

    [LibraryImport("mfplat.dll")]
    public static partial int MFCreateAttributes(nint* attributes, uint initialSize);

    [LibraryImport("mfplat.dll")]
    public static partial int MFCreateMediaType(nint* mediaType);

    [LibraryImport("mfplat.dll", EntryPoint = "MFTEnumEx")]
    private static partial int MFTEnumExNative(Guid category, uint flags, MftRegisterTypeInfo* input, MftRegisterTypeInfo* output, nint** activates, uint* count);

    public static int MFTEnumEx(Guid category, uint flags, MftRegisterTypeInfo* input, MftRegisterTypeInfo* output, nint** activates, uint* count)
    {
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.Enter("MFTEnumEx", flags);
        var hr = MFTEnumExNative(category, flags, input, output, activates, count);
        crumb.Leave(hr);
        return hr;
    }

    /// <summary>MFTEnum2: MFTs of a category filtered by attributes (MFT_ENUM_ADAPTER_LUID: one adapter's hardware MFTs).</summary>
    [LibraryImport("mfplat.dll", EntryPoint = "MFTEnum2")]
    private static partial int MFTEnum2Native(Guid category, uint flags, MftRegisterTypeInfo* input, MftRegisterTypeInfo* output, nint attributes, nint** activates, uint* count);

    public static int MFTEnum2(Guid category, uint flags, MftRegisterTypeInfo* input, MftRegisterTypeInfo* output, nint attributes, nint** activates, uint* count)
    {
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.Enter("MFTEnum2", flags);
        var hr = MFTEnum2Native(category, flags, input, output, attributes, activates, count);
        crumb.Leave(hr);
        return hr;
    }

    [LibraryImport("mfreadwrite.dll", EntryPoint = "MFCreateSourceReaderFromURL", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MFCreateSourceReaderFromURLNative(string url, nint attributes, nint* reader);

    /// <summary>Creates a Source Reader over a file (every MF decoder open goes through here, with a breadcrumb around the call).</summary>
    public static int MFCreateSourceReaderFromURL(string url, nint attributes, nint* reader)
    {
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.Enter("MF.Open", System.IO.Path.GetFileName(url));
        var hr = MFCreateSourceReaderFromURLNative(url, attributes, reader);
        crumb.Leave(hr);
        return hr;
    }

    // ----- IMFAttributes (also IMFMediaType, IMFSample, IMFActivate) -----

    public static int GetUInt32(nint attributes, in Guid key, out uint value)
    {
        uint result = 0;
        int hr;
        fixed (Guid* k = &key)
            hr = ((delegate* unmanaged<nint, Guid*, uint*, int>)Com.Table(attributes)[IMFAttributesSlot.GetUINT32])(attributes, k, &result);
        value = result;
        return hr;
    }

    public static int GetUInt64(nint attributes, in Guid key, out ulong value)
    {
        ulong result = 0;
        int hr;
        fixed (Guid* k = &key)
            hr = ((delegate* unmanaged<nint, Guid*, ulong*, int>)Com.Table(attributes)[IMFAttributesSlot.GetUINT64])(attributes, k, &result);
        value = result;
        return hr;
    }

    public static int GetGuid(nint attributes, in Guid key, out Guid value)
    {
        Guid result = default;
        int hr;
        fixed (Guid* k = &key)
            hr = ((delegate* unmanaged<nint, Guid*, Guid*, int>)Com.Table(attributes)[IMFAttributesSlot.GetGUID])(attributes, k, &result);
        value = result;
        return hr;
    }

    public static int GetBlob(nint attributes, in Guid key, void* buffer, uint size)
    {
        uint written;
        fixed (Guid* k = &key)
            return ((delegate* unmanaged<nint, Guid*, void*, uint, uint*, int>)Com.Table(attributes)[IMFAttributesSlot.GetBlob])(attributes, k, buffer, size, &written);
    }

    public static string? GetString(nint attributes, in Guid key)
    {
        nint text;
        uint length;
        fixed (Guid* k = &key)
        {
            if (((delegate* unmanaged<nint, Guid*, nint*, uint*, int>)Com.Table(attributes)[IMFAttributesSlot.GetAllocatedString])(attributes, k, &text, &length) < 0)
                return null;
        }

        try
        {
            return new string((char*)text, 0, (int)length);
        }
        finally
        {
            Com.CoTaskMemFree(text);
        }
    }

    public static void SetUInt32(nint attributes, in Guid key, uint value)
    {
        fixed (Guid* k = &key)
            Com.Check(((delegate* unmanaged<nint, Guid*, uint, int>)Com.Table(attributes)[IMFAttributesSlot.SetUINT32])(attributes, k, value), "IMFAttributes::SetUINT32");
    }

    public static void SetGuid(nint attributes, in Guid key, in Guid value)
    {
        fixed (Guid* k = &key)
        fixed (Guid* v = &value)
            Com.Check(((delegate* unmanaged<nint, Guid*, Guid*, int>)Com.Table(attributes)[IMFAttributesSlot.SetGUID])(attributes, k, v), "IMFAttributes::SetGUID");
    }

    public static void SetBlob(nint attributes, in Guid key, void* data, uint size)
    {
        fixed (Guid* k = &key)
            Com.Check(((delegate* unmanaged<nint, Guid*, void*, uint, int>)Com.Table(attributes)[IMFAttributesSlot.SetBlob])(attributes, k, data, size), "IMFAttributes::SetBlob");
    }

    // ----- IMFSourceReader -----

    public static int SetStreamSelection(nint reader, uint stream, bool selected) =>
        ((delegate* unmanaged<nint, uint, int, int>)Com.Table(reader)[IMFSourceReaderSlot.SetStreamSelection])(reader, stream, selected ? 1 : 0);

    public static int GetNativeMediaType(nint reader, uint stream, uint index, out nint mediaType)
    {
        nint result = 0;
        var hr = ((delegate* unmanaged<nint, uint, uint, nint*, int>)Com.Table(reader)[IMFSourceReaderSlot.GetNativeMediaType])(reader, stream, index, &result);
        mediaType = result;
        return hr;
    }

    public static int GetCurrentMediaType(nint reader, uint stream, out nint mediaType)
    {
        nint result = 0;
        var hr = ((delegate* unmanaged<nint, uint, nint*, int>)Com.Table(reader)[IMFSourceReaderSlot.GetCurrentMediaType])(reader, stream, &result);
        mediaType = result;
        return hr;
    }

    public static int SetCurrentMediaType(nint reader, uint stream, nint mediaType) =>
        ((delegate* unmanaged<nint, uint, uint*, nint, int>)Com.Table(reader)[IMFSourceReaderSlot.SetCurrentMediaType])(reader, stream, null, mediaType);

    /// <summary>Seeks to a time in 100 ns units (the reader lands on the key frame at or before it).</summary>
    public static int SetCurrentPosition(nint reader, long ticks)
    {
        var position = new PropVariant { Type = PropVariant.I8, Value = ticks };
        var format = Guid.Empty;
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.Enter("MF.SetCurrentPosition", ticks);
        var hr = ((delegate* unmanaged<nint, Guid*, PropVariant*, int>)Com.Table(reader)[IMFSourceReaderSlot.SetCurrentPosition])(reader, &format, &position);
        crumb.Leave(hr);
        return hr;
    }

    public static int ReadSample(nint reader, uint stream, out uint flags, out long timestamp, out nint sample)
    {
        uint actual, f;
        long time;
        nint s = 0;
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.EnterHot("MF.ReadSample", stream);
        var hr = ((delegate* unmanaged<nint, uint, uint, uint*, uint*, long*, nint*, int>)Com.Table(reader)[IMFSourceReaderSlot.ReadSample])(reader, stream, 0, &actual, &f, &time, &s);
        crumb.Leave(hr);
        flags = f;
        timestamp = time;
        sample = s;
        return hr;
    }

    /// <summary>IMFSourceReader::ReadSample across all selected streams; <paramref name="stream"/> reports which stream the sample is from.</summary>
    public static int ReadSampleAny(nint reader, out uint stream, out uint flags, out long timestamp, out nint sample)
    {
        uint actual, f;
        long time;
        nint s = 0;
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.EnterHot("MF.ReadSampleAny");
        var hr = ((delegate* unmanaged<nint, uint, uint, uint*, uint*, long*, nint*, int>)Com.Table(reader)[IMFSourceReaderSlot.ReadSample])(reader, AllStreams, 0, &actual, &f, &time, &s);
        crumb.Leave(hr);
        (stream, flags, timestamp, sample) = (actual, f, time, s);
        return hr;
    }

    public static int Flush(nint reader, uint stream)
    {
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.Enter("MF.Flush", stream);
        var hr = ((delegate* unmanaged<nint, uint, int>)Com.Table(reader)[IMFSourceReaderSlot.Flush])(reader, stream);
        crumb.Leave(hr);
        return hr;
    }

    /// <summary>Source duration in 100 ns units (MF_PD_DURATION); 0 when not reported.</summary>
    public static long Duration(nint reader)
    {
        var value = default(PropVariant);
        var key = MfGuids.Duration;
        var hr = ((delegate* unmanaged<nint, uint, Guid*, PropVariant*, int>)Com.Table(reader)[IMFSourceReaderSlot.GetPresentationAttribute])(reader, MediaSource, &key, &value);
        return hr >= 0 && value.Type == PropVariant.UI8 ? value.Value : 0;
    }

    // ----- IMFSample and its buffers -----

    public static int GetBufferByIndex(nint sample, uint index, out nint buffer)
    {
        nint result = 0;
        var hr = ((delegate* unmanaged<nint, uint, nint*, int>)Com.Table(sample)[IMFSampleSlot.GetBufferByIndex])(sample, index, &result);
        buffer = result;
        return hr;
    }

    public static long SampleTime(nint sample)
    {
        long time = 0;
        ((delegate* unmanaged<nint, long*, int>)Com.Table(sample)[IMFSampleSlot.GetSampleTime])(sample, &time);
        return time;
    }

    public static long SampleDuration(nint sample)
    {
        long time = 0;
        ((delegate* unmanaged<nint, long*, int>)Com.Table(sample)[IMFSampleSlot.GetSampleDuration])(sample, &time);
        return time;
    }

    /// <summary>IMFSample::ConvertToContiguousBuffer: the sample's bytes in one buffer (a compressed access unit for the native decoder).</summary>
    public static int ConvertToContiguousBuffer(nint sample, out nint buffer)
    {
        nint result = 0;
        var hr = ((delegate* unmanaged<nint, nint*, int>)Com.Table(sample)[IMFSampleSlot.ConvertToContiguousBuffer])(sample, &result);
        buffer = hr < 0 ? 0 : result;
        return hr;
    }

    /// <summary>IMF2DBuffer::Lock2D: first scanline and pitch (negative for bottom-up images).</summary>
    public static int Lock2D(nint buffer2D, out byte* scanline0, out int pitch)
    {
        byte* line;
        int p;
        var hr = ((delegate* unmanaged<nint, byte**, int*, int>)Com.Table(buffer2D)[IMF2DBufferSlot.Lock2D])(buffer2D, &line, &p);
        scanline0 = line;
        pitch = p;
        return hr;
    }

    public static int Unlock2D(nint buffer2D) => ((delegate* unmanaged<nint, int>)Com.Table(buffer2D)[IMF2DBufferSlot.Unlock2D])(buffer2D);

    /// <summary>IMFMediaBuffer::Lock (for buffers without IMF2DBuffer).</summary>
    public static int Lock(nint buffer, out byte* data, out uint length)
    {
        byte* d;
        uint max, current;
        var hr = ((delegate* unmanaged<nint, byte**, uint*, uint*, int>)Com.Table(buffer)[IMFMediaBufferSlot.Lock])(buffer, &d, &max, &current);
        data = d;
        length = current;
        return hr;
    }

    public static int Unlock(nint buffer) => ((delegate* unmanaged<nint, int>)Com.Table(buffer)[IMFMediaBufferSlot.Unlock])(buffer);
}

// ----- Directly driven Media Foundation transforms: Export Quality Preview encoder and decoder -----
//
// IMFTransform, ICodecAPI, IMFMediaEventGenerator, IMFActivate and the sample/buffer calls the encode loopback needs (ExportLoopbackPreview,
// MfLoopbackCodec). GUIDs, values and vtable slots are verified against the Windows SDK 10.0.26100 headers (mftransform.h, mfapi.h,
// mfobjects.h, codecapi.h, strmif.h, mferror.h).

/// <summary>Transform interface ids (mftransform.h, strmif.h, mfobjects.h, mfd3d12.h).</summary>
internal static class MfIid
{
    public static readonly Guid Transform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    public static readonly Guid CodecApi = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    public static readonly Guid MediaEventGenerator = new("2cd0bd52-bcd5-4b89-b62c-eadc0c031e7d");
    public static readonly Guid DxgiDeviceManager = new("eb533d5d-2db6-40f8-97a9-494692014f07");
    public static readonly Guid DxgiBuffer = new("e7174cfa-1c9e-48b1-8866-626226bfc258");
    public static readonly Guid D3D12SyncObject = new("802302b0-82de-45e1-b421-f19ee5bdaf23");
    public static readonly Guid D3D12SyncCommands = new("09d0f835-92ff-4e53-8efa-40faa551f233");
}

/// <summary>Transform and media-type attributes (mftransform.h, mfapi.h, mfd3d12.h).</summary>
internal static class MftGuids
{
    public static readonly Guid TransformAsync = new("f81a699a-649a-497d-8c73-29f8fed6ad7a");
    public static readonly Guid TransformAsyncUnlock = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    public static readonly Guid AvgBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    public static readonly Guid InterlaceMode = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    public static readonly Guid PixelAspectRatio = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    public static readonly Guid Mpeg2Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    public static readonly Guid MpegSequenceHeader = new("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");

    /// <summary>MF_SA_D3D12_AWARE (mfd3d12.h): MFT supports pure-D3D12 IMFDXGIDeviceManager and ID3D12Resource surfaces.</summary>
    public static readonly Guid D3D12Aware = new("77f0bacb-17a8-4a50-9a7d-a5cc09d39d44");

    /// <summary>MF_D3D12_SYNCHRONIZATION_OBJECT (mfd3d12.h): attached via IMFDXGIBuffer::SetUnknown on D3D12 surface buffers.</summary>
    public static readonly Guid D3D12SyncObject = new("2a7c8d6a-85a6-494d-a046-06ea1a138f4b");

    /// <summary>MFVideoInterlace_Progressive.</summary>
    public const uint Progressive = 2;

    /// <summary>eAVEncH264VProfile_High.</summary>
    public const uint H264High = 100;
}

/// <summary>Encoder settings (codecapi.h); VT_UI4 unless noted.</summary>
internal static class CodecApi
{
    /// <summary>eAVEncCommonRateControlMode: 0 CBR, 1 peak-constrained VBR, 2 unconstrained VBR, 3 quality, 4 low-delay VBR.</summary>
    public static readonly Guid RateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid MeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid MaxBitRate = new("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
    public static readonly Guid BufferSize = new("0db96574-b6a4-4c8b-8106-3773de0310cd");

    /// <summary>Quality-mode target, 0 (smallest) to 100 (best).</summary>
    public static readonly Guid Quality = new("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");

    /// <summary>0 (fastest) to 100 (best quality): the closest hardware-encoder equivalent of a preset.</summary>
    public static readonly Guid QualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");

    /// <summary>VT_BOOL; the same GUID as MF_LOW_LATENCY (<see cref="MfGuids.LowLatency"/>).</summary>
    public static readonly Guid LowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid GopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid DefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");

    /// <summary>1 forces the next frame to be a key frame.</summary>
    public static readonly Guid ForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");

    public const ushort VtBool = 11, VtUi4 = 19;
}

/// <summary>MFT_OUTPUT_STREAM_INFO.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MftOutputStreamInfo
{
    public uint Flags, Size, Alignment;

    /// <summary>MFT_OUTPUT_STREAM_PROVIDES_SAMPLES, MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES.</summary>
    public const uint ProvidesSamples = 0x100, CanProvideSamples = 0x200;
}

/// <summary>MFT_OUTPUT_DATA_BUFFER (32 bytes on 64-bit Windows).</summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
internal struct MftOutputDataBuffer
{
    [FieldOffset(0)] public uint StreamId;
    [FieldOffset(8)] public nint Sample;
    [FieldOffset(16)] public uint Status;
    [FieldOffset(24)] public nint Events;
}

internal static unsafe partial class Mf
{
    /// <summary>MFT_ENUM_FLAG_SYNCMFT, MFT_ENUM_FLAG_ASYNCMFT (mfapi.h).</summary>
    public const uint EnumSyncMft = 0x1, EnumAsyncMft = 0x2;

    /// <summary>MFT_MESSAGE_TYPE (mftransform.h).</summary>
    public const uint MessageFlush = 0, MessageDrain = 1, MessageSetD3DManager = 2, MessageBeginStreaming = 0x10000000,
        MessageEndStreaming = 0x10000001, MessageEndOfStream = 0x10000002, MessageStartOfStream = 0x10000003;

    /// <summary>MediaEventType (mfobjects.h): METransformUnknown is 600.</summary>
    public const uint EventNeedInput = 601, EventHaveOutput = 602, EventDrainComplete = 603;

    /// <summary>MF_EVENT_FLAG_NO_WAIT.</summary>
    public const uint EventNoWait = 1;

    /// <summary>Transform HRESULTs (mferror.h).</summary>
    public const int NeedMoreInput = unchecked((int)0xC00D6D72), StreamChange = unchecked((int)0xC00D6D61), NotAccepting = unchecked((int)0xC00D36B5),
        NoEventsAvailable = unchecked((int)0xC00D3E80), TypeNotSet = unchecked((int)0xC00D6D60), NoMoreTypes = unchecked((int)0xC00D36B9);

    [LibraryImport("mfplat.dll")]
    public static partial int MFCreateSample(nint* sample);

    [LibraryImport("mfplat.dll")]
    public static partial int MFCreateMemoryBuffer(uint maxLength, nint* buffer);

    // ----- IMFAttributes (additional) -----

    public static void SetUInt64(nint attributes, in Guid key, ulong value)
    {
        fixed (Guid* k = &key)
            Com.Check(((delegate* unmanaged<nint, Guid*, ulong, int>)Com.Table(attributes)[IMFAttributesSlot.SetUINT64])(attributes, k, value), "IMFAttributes::SetUINT64");
    }

    /// <summary>Packs two 32-bit values as MFSetAttributeSize/MFSetAttributeRatio do: the first in the high half.</summary>
    public static void SetPair(nint attributes, in Guid key, uint high, uint low) => SetUInt64(attributes, key, ((ulong)high << 32) | low);

    /// <summary>IMFAttributes::GetBlobSize then GetBlob: a blob attribute's bytes, null when absent.</summary>
    public static byte[]? GetBlobBytes(nint attributes, in Guid key)
    {
        uint size;
        fixed (Guid* k = &key)
        {
            if (((delegate* unmanaged<nint, Guid*, uint*, int>)Com.Table(attributes)[IMFAttributesSlot.GetBlobSize])(attributes, k, &size) < 0 || size == 0)
                return null;
        }

        var bytes = new byte[size];
        fixed (byte* b = bytes)
            return GetBlob(attributes, key, b, size) < 0 ? null : bytes;
    }

    // ----- IMFActivate -----

    /// <summary>IMFActivate::ActivateObject for IMFTransform.</summary>
    public static int ActivateTransform(nint activate, out nint transform)
    {
        nint result = 0;
        var id = MfIid.Transform;
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.Enter("MFT.ActivateObject");
        var hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)Com.Table(activate)[IMFActivateSlot.ActivateObject])(activate, &id, &result);
        crumb.Leave(hr);
        transform = result;
        return hr;
    }

    public static int ShutdownObject(nint activate)
    {
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.Enter("MFT.ShutdownObject");
        var hr = ((delegate* unmanaged<nint, int>)Com.Table(activate)[IMFActivateSlot.ShutdownObject])(activate);
        crumb.Leave(hr);
        return hr;
    }

    // ----- IMFTransform -----

    public static int GetOutputStreamInfo(nint transform, uint stream, out MftOutputStreamInfo info)
    {
        MftOutputStreamInfo result;
        var hr = ((delegate* unmanaged<nint, uint, MftOutputStreamInfo*, int>)Com.Table(transform)[IMFTransformSlot.GetOutputStreamInfo])(transform, stream, &result);
        info = result;
        return hr;
    }

    /// <summary>IMFTransform::GetAttributes: the transform's own attribute store (0 when none).</summary>
    public static nint TransformAttributes(nint transform)
    {
        nint result = 0;
        return ((delegate* unmanaged<nint, nint*, int>)Com.Table(transform)[IMFTransformSlot.GetAttributes])(transform, &result) < 0 ? 0 : result;
    }

    public static int GetInputAvailableType(nint transform, uint stream, uint index, out nint mediaType)
    {
        nint result = 0;
        var hr = ((delegate* unmanaged<nint, uint, uint, nint*, int>)Com.Table(transform)[IMFTransformSlot.GetInputAvailableType])(transform, stream, index, &result);
        mediaType = result;
        return hr;
    }

    public static int GetOutputAvailableType(nint transform, uint stream, uint index, out nint mediaType)
    {
        nint result = 0;
        var hr = ((delegate* unmanaged<nint, uint, uint, nint*, int>)Com.Table(transform)[IMFTransformSlot.GetOutputAvailableType])(transform, stream, index, &result);
        mediaType = result;
        return hr;
    }

    public static int SetInputType(nint transform, uint stream, nint mediaType) =>
        ((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Table(transform)[IMFTransformSlot.SetInputType])(transform, stream, mediaType, 0);

    public static int SetOutputType(nint transform, uint stream, nint mediaType) =>
        ((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Table(transform)[IMFTransformSlot.SetOutputType])(transform, stream, mediaType, 0);

    public static int GetInputCurrentType(nint transform, uint stream, out nint mediaType)
    {
        nint result = 0;
        var hr = ((delegate* unmanaged<nint, uint, nint*, int>)Com.Table(transform)[IMFTransformSlot.GetInputCurrentType])(transform, stream, &result);
        mediaType = result;
        return hr;
    }

    /// <summary>
    /// A media type's row pitch in bytes (MF_MT_DEFAULT_STRIDE, its magnitude: a bottom-up type is negative) and rows per plane
    /// (MF_MT_FRAME_SIZE's height); 0 for what it does not say.
    /// </summary>
    public static (int Stride, int Rows) Layout(nint mediaType)
    {
        var stride = GetUInt32(mediaType, MfGuids.DefaultStride, out var value) >= 0 ? Math.Abs((int)value) : 0;
        var rows = GetUInt64(mediaType, MfGuids.FrameSize, out var size) >= 0 ? (int)(size & 0xFFFFFFFF) : 0;
        return (stride, rows);
    }

    public static int GetOutputCurrentType(nint transform, uint stream, out nint mediaType)
    {
        nint result = 0;
        var hr = ((delegate* unmanaged<nint, uint, nint*, int>)Com.Table(transform)[IMFTransformSlot.GetOutputCurrentType])(transform, stream, &result);
        mediaType = result;
        return hr;
    }

    public static int ProcessMessage(nint transform, uint message, nint parameter)
    {
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.Enter("MFT.ProcessMessage", message);
        var hr = ((delegate* unmanaged<nint, uint, nint, int>)Com.Table(transform)[IMFTransformSlot.ProcessMessage])(transform, message, parameter);
        crumb.Leave(hr);
        return hr;
    }

    public static int ProcessInput(nint transform, uint stream, nint sample)
    {
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.EnterHot("MFT.ProcessInput");
        var hr = ((delegate* unmanaged<nint, uint, nint, uint, int>)Com.Table(transform)[IMFTransformSlot.ProcessInput])(transform, stream, sample, 0);
        crumb.Leave(hr);
        return hr;
    }

    /// <summary>IMFTransform::ProcessOutput for one stream; the sample and events come back in <paramref name="buffer"/>.</summary>
    public static int ProcessOutput(nint transform, ref MftOutputDataBuffer buffer, out uint status)
    {
        uint result = 0;
        int hr;
        var crumb = HandPegApp.Services.GpuNativeBreadcrumbs.EnterHot("MFT.ProcessOutput");
        fixed (MftOutputDataBuffer* b = &buffer)
            hr = ((delegate* unmanaged<nint, uint, uint, MftOutputDataBuffer*, uint*, int>)Com.Table(transform)[IMFTransformSlot.ProcessOutput])(transform, 0, 1, b, &result);
        crumb.Leave(hr);
        status = result;
        return hr;
    }

    // ----- IMFMediaEventGenerator and IMFMediaEvent -----

    /// <summary>IMFMediaEventGenerator::GetEvent without waiting: <see cref="NoEventsAvailable"/> when none is queued.</summary>
    public static int GetEventNoWait(nint generator, out nint mediaEvent)
    {
        nint result = 0;
        var hr = ((delegate* unmanaged<nint, uint, nint*, int>)Com.Table(generator)[IMFMediaEventGeneratorSlot.GetEvent])(generator, EventNoWait, &result);
        mediaEvent = result;
        return hr;
    }

    public static uint EventType(nint mediaEvent)
    {
        uint type = 0;
        ((delegate* unmanaged<nint, uint*, int>)Com.Table(mediaEvent)[IMFMediaEventSlot.GetEventType])(mediaEvent, &type);
        return type;
    }

    public static int EventStatus(nint mediaEvent)
    {
        var status = 0;
        ((delegate* unmanaged<nint, int*, int>)Com.Table(mediaEvent)[IMFMediaEventSlot.GetStatus])(mediaEvent, &status);
        return status;
    }

    // ----- ICodecAPI -----

    /// <summary>ICodecAPI::IsModifiable: S_OK when the setting may change while streaming.</summary>
    public static bool IsModifiable(nint codecApi, in Guid api)
    {
        fixed (Guid* a = &api)
            return ((delegate* unmanaged<nint, Guid*, int>)Com.Table(codecApi)[ICodecAPISlot.IsModifiable])(codecApi, a) == 0;
    }

    /// <summary>ICodecAPI::SetValue with a VT_UI4 (the 24-byte PropVariant matches the VARIANT layout for it).</summary>
    public static int SetCodecValue(nint codecApi, in Guid api, uint value)
    {
        var variant = new PropVariant { Type = CodecApi.VtUi4, Value = value };
        fixed (Guid* a = &api)
            return ((delegate* unmanaged<nint, Guid*, PropVariant*, int>)Com.Table(codecApi)[ICodecAPISlot.SetValue])(codecApi, a, &variant);
    }

    /// <summary>ICodecAPI::SetValue with a VT_BOOL (VARIANT_TRUE is -1 in the low 16 bits).</summary>
    public static int SetCodecBool(nint codecApi, in Guid api, bool value)
    {
        var variant = new PropVariant { Type = CodecApi.VtBool, Value = value ? 0xFFFF : 0 };
        fixed (Guid* a = &api)
            return ((delegate* unmanaged<nint, Guid*, PropVariant*, int>)Com.Table(codecApi)[ICodecAPISlot.SetValue])(codecApi, a, &variant);
    }

    // ----- IMFSample and IMFMediaBuffer (additional) -----

    public static int SetSampleTime(nint sample, long time) => ((delegate* unmanaged<nint, long, int>)Com.Table(sample)[IMFSampleSlot.SetSampleTime])(sample, time);

    public static int SetSampleDuration(nint sample, long duration) => ((delegate* unmanaged<nint, long, int>)Com.Table(sample)[IMFSampleSlot.SetSampleDuration])(sample, duration);

    public static int GetBufferCount(nint sample, out uint count)
    {
        uint result = 0;
        var hr = ((delegate* unmanaged<nint, uint*, int>)Com.Table(sample)[IMFSampleSlot.GetBufferCount])(sample, &result);
        count = result;
        return hr;
    }

    public static int AddBuffer(nint sample, nint buffer) => ((delegate* unmanaged<nint, nint, int>)Com.Table(sample)[IMFSampleSlot.AddBuffer])(sample, buffer);

    public static int SetCurrentLength(nint buffer, uint length) => ((delegate* unmanaged<nint, uint, int>)Com.Table(buffer)[IMFMediaBufferSlot.SetCurrentLength])(buffer, length);

    // ----- Same-LUID pure-D3D12 DXGI surface sharing (Pass 6.1.1; mfapi.h, mfobjects.h, mfd3d12.h) -----

    [LibraryImport("mfplat.dll")]
    public static partial int MFCreateDXGIDeviceManager(uint* resetToken, nint* deviceManager);

    [LibraryImport("mfplat.dll")]
    public static partial int MFCreateDXGISurfaceBuffer(Guid* riid, nint surface, uint subresourceIndex, int bottomUpWhenLinear, nint* buffer);

    private static readonly object D3D12SyncGate = new();
    private static bool _d3d12SyncProbed;
    private static delegate* unmanaged<nint, Guid*, nint*, int> _createD3D12Sync;

    /// <summary>Creates an IMFDXGIDeviceManager bound to <paramref name="d3d12Device"/> (MF_DXGI_DEVICE_MANAGER_MODE_D3D12); false if OS refuses D3D12 mode.</summary>
    public static bool TryCreateD3D12DeviceManager(nint d3d12Device, out nint manager)
    {
        manager = 0;
        if (d3d12Device == 0)
            return false;
        uint resetToken = 0;
        nint made = 0;
        if (MFCreateDXGIDeviceManager(&resetToken, &made) < 0 || made == 0)
            return false;

        var hr = ResetDevice(made, d3d12Device, resetToken);
        if (hr < 0)
        {
            Com.Release(ref made);
            return false;
        }

        manager = made;
        return true;
    }

    public static int ResetDevice(nint deviceManager, nint d3d12Device, uint resetToken) =>
        ((delegate* unmanaged<nint, nint, uint, int>)Com.Table(deviceManager)[IMFDXGIDeviceManagerSlot.ResetDevice])(deviceManager, d3d12Device, resetToken);

    /// <summary>Wraps an ID3D12Resource texture in an IMFMediaBuffer (IMFDXGIBuffer) for zero-readback same-LUID MF encoding.</summary>
    public static int CreateDxgiSurfaceBuffer(nint d3d12Resource, uint subresourceIndex, out nint buffer)
    {
        var id = Iid.D3D12Resource;
        nint made = 0;
        var hr = MFCreateDXGISurfaceBuffer(&id, d3d12Resource, subresourceIndex, 0, &made);
        buffer = hr < 0 ? 0 : made;
        return hr;
    }

    public static int DxgiBufferGetResource(nint dxgiBuffer, in Guid riid, out nint resource)
    {
        nint made = 0;
        int hr;
        fixed (Guid* id = &riid)
            hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)Com.Table(dxgiBuffer)[IMFDXGIBufferSlot.GetResource])(dxgiBuffer, id, &made);
        resource = hr < 0 ? 0 : made;
        return hr;
    }

    public static int DxgiBufferSetUnknown(nint dxgiBuffer, in Guid key, nint unknown)
    {
        fixed (Guid* k = &key)
            return ((delegate* unmanaged<nint, Guid*, nint, int>)Com.Table(dxgiBuffer)[IMFDXGIBufferSlot.SetUnknown])(dxgiBuffer, k, unknown);
    }

    /// <summary>Dynamically resolves MFCreateD3D12SynchronizationObject (Windows 11+) without failing load on older Windows builds.</summary>
    public static bool TryCreateD3D12SyncObject(nint d3d12Device, out nint syncObject)
    {
        syncObject = 0;
        if (d3d12Device == 0)
            return false;

        lock (D3D12SyncGate)
        {
            if (!_d3d12SyncProbed)
            {
                _d3d12SyncProbed = true;
                if (NativeLibrary.TryLoad("mfplat.dll", out var mod) && NativeLibrary.TryGetExport(mod, "MFCreateD3D12SynchronizationObject", out var proc))
                    _createD3D12Sync = (delegate* unmanaged<nint, Guid*, nint*, int>)proc;
            }
        }

        if (_createD3D12Sync is null)
            return false;

        var id = MfIid.D3D12SyncObject;
        nint made = 0;
        if (_createD3D12Sync(d3d12Device, &id, &made) < 0 || made == 0)
            return false;

        syncObject = made;
        return true;
    }

    public static int D3D12SyncEnqueueReady(nint syncCommands, nint producerQueue) =>
        ((delegate* unmanaged<nint, nint, int>)Com.Table(syncCommands)[IMFD3D12SyncCommandsSlot.EnqueueResourceReady])(syncCommands, producerQueue);

    public static int D3D12SyncReset(nint syncObject) =>
        ((delegate* unmanaged<nint, int>)Com.Table(syncObject)[IMFD3D12SyncObjectSlot.Reset])(syncObject);
}
