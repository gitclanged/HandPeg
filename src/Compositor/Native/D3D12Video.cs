using System.Numerics;
using System.Runtime.InteropServices;

namespace HandPegApp.Compositor.Native;

// ----- Direct3D 12 Video decode (d3d12video.h), the DXVA structures it takes (dxva.h) and the H.264 / HEVC syntax that fills them -----
//
// Pass 6.0A, native D3D12 decode: the compositor worker's own ID3D12VideoDecoder on the device's VideoDecode queue writes NV12 / P010
// pictures straight into D3D12 textures (no D3D11 device, no ID3D10Multithread lock, no Media Foundation decoder MFT). Media Foundation
// only demuxes (compressed samples); this file parses what DXVA needs from the bitstream: H.264 SPS / PPS / slice headers (frame_mbs_only
// streams) and HEVC SPS / PPS / slice segment headers (Main and Main 10). Short slice format: the driver parses the rest of each slice.

/// <summary>D3D12 Video constants, decode profiles and the ID3D12VideoDevice / ID3D12VideoDecodeCommandList calls the decoder makes.</summary>
internal static unsafe class D3D12Video
{
    /// <summary>D3D12_FEATURE_VIDEO_DECODE_SUPPORT.</summary>
    public const uint FeatureDecodeSupport = 0;

    /// <summary>D3D12_VIDEO_DECODE_SUPPORT_FLAG_SUPPORTED.</summary>
    public const uint DecodeSupported = 1;

    /// <summary>D3D12_VIDEO_DECODE_CONFIGURATION_FLAGS.</summary>
    public const uint ConfigHeightAlignment32 = 0x1, ConfigPostProcessing = 0x2, ConfigReferenceOnlyAllocations = 0x4, ConfigResolutionChange = 0x8;

    /// <summary>D3D12_VIDEO_DECODE_ARGUMENT_TYPE.</summary>
    public const uint ArgumentPictureParameters = 0, ArgumentInverseQuantizationMatrix = 1, ArgumentSliceControl = 2;

    /// <summary>D3D12_VIDEO_DECODE_MAX_ARGUMENTS.</summary>
    public const int MaxArguments = 10;

    /// <summary>D3D12_VIDEO_DECODE_PROFILE_H264 (DXVA2_ModeH264_VLD_NoFGT).</summary>
    public static readonly Guid ProfileH264 = new("1b81be68-a0c7-11d3-b984-00c04f2e73c5");

    /// <summary>D3D12_VIDEO_DECODE_PROFILE_HEVC_MAIN.</summary>
    public static readonly Guid ProfileHevcMain = new("5b11d51b-2f4c-4452-bcc3-09f2a1160cc0");

    /// <summary>D3D12_VIDEO_DECODE_PROFILE_HEVC_MAIN10.</summary>
    public static readonly Guid ProfileHevcMain10 = new("107af0e0-ef1a-4d19-aba8-67a163073d13");

    /// <summary>ID3D12VideoDevice::CheckFeatureSupport(D3D12_FEATURE_VIDEO_DECODE_SUPPORT); false when the call itself fails.</summary>
    public static bool CheckDecodeSupport(nint videoDevice, ref FeatureDataVideoDecodeSupport support)
    {
        fixed (FeatureDataVideoDecodeSupport* data = &support)
            return ((delegate* unmanaged<nint, uint, void*, uint, int>)Com.Table(videoDevice)[ID3D12VideoDeviceSlot.CheckFeatureSupport])(
                videoDevice, FeatureDecodeSupport, data, (uint)sizeof(FeatureDataVideoDecodeSupport)) >= 0;
    }

    public static int CreateDecoder(nint videoDevice, in VideoDecoderDesc desc, out nint decoder)
    {
        nint made = 0;
        var id = Iid.D3D12VideoDecoder;
        fixed (VideoDecoderDesc* d = &desc)
        {
            var hr = ((delegate* unmanaged<nint, VideoDecoderDesc*, Guid*, nint*, int>)Com.Table(videoDevice)[ID3D12VideoDeviceSlot.CreateVideoDecoder])(videoDevice, d, &id, &made);
            decoder = hr < 0 ? 0 : made;
            return hr;
        }
    }

    public static int CreateDecoderHeap(nint videoDevice, in VideoDecoderHeapDesc desc, out nint heap)
    {
        nint made = 0;
        var id = Iid.D3D12VideoDecoderHeap;
        fixed (VideoDecoderHeapDesc* d = &desc)
        {
            var hr = ((delegate* unmanaged<nint, VideoDecoderHeapDesc*, Guid*, nint*, int>)Com.Table(videoDevice)[ID3D12VideoDeviceSlot.CreateVideoDecoderHeap])(videoDevice, d, &id, &made);
            heap = hr < 0 ? 0 : made;
            return hr;
        }
    }

    public static int Close(nint list) => ((delegate* unmanaged<nint, int>)Com.Table(list)[ID3D12VideoDecodeCommandListSlot.Close])(list);

    public static int Reset(nint list, nint allocator) => ((delegate* unmanaged<nint, nint, int>)Com.Table(list)[ID3D12VideoDecodeCommandListSlot.Reset])(list, allocator);

    public static void ResourceBarrier(nint list, uint count, ResourceBarrier* barriers) =>
        ((delegate* unmanaged<nint, uint, ResourceBarrier*, void>)Com.Table(list)[ID3D12VideoDecodeCommandListSlot.ResourceBarrier])(list, count, barriers);

    public static void DecodeFrame(nint list, nint decoder, VideoDecodeOutputStreamArguments* output, VideoDecodeInputStreamArguments* input) =>
        ((delegate* unmanaged<nint, nint, VideoDecodeOutputStreamArguments*, VideoDecodeInputStreamArguments*, void>)Com.Table(list)[ID3D12VideoDecodeCommandListSlot.DecodeFrame])(list, decoder, output, input);

    // ----- Pass 6.0A5 (A6, B3): VP9 / AV1 profiles, reference-only DPBs and DecodeFrame1 output conversion -----

    /// <summary>D3D12_VIDEO_DECODE_PROFILE_VP9 (Profile 0: 8-bit 4:2:0) and D3D12_VIDEO_DECODE_PROFILE_VP9_10BIT_PROFILE2.</summary>
    public static readonly Guid ProfileVp9 = new("463707f8-a1d0-4585-876d-83aa6d60b89e"), ProfileVp9Profile2 = new("a4c749ef-6ecf-48aa-8448-50a7a1165ff7");

    /// <summary>D3D12_VIDEO_DECODE_PROFILE_AV1_PROFILE0 (probed only: AV1 decodes through Media Foundation until its picture builder lands).</summary>
    public static readonly Guid ProfileAv1Profile0 = new("b8be4ccb-cf53-46ba-8d59-d6b8a6da5d2a");

    /// <summary>IID_ID3D12VideoDecodeCommandList1 (DecodeFrame1: decode output conversion).</summary>
    public static readonly Guid IidDecodeCommandList1 = new("d52f011b-b56e-453c-a05a-a7f311c8f472");

    /// <summary>D3D12_RESOURCE_FLAG_DENY_SHADER_RESOURCE | D3D12_RESOURCE_FLAG_VIDEO_DECODE_REFERENCE_ONLY: a reference-only DPB.</summary>
    public const uint ResourceFlagReferenceOnly = 0x8 | 0x40;

    /// <summary>DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709: decode and output colour space of a conversion that only moves the picture.</summary>
    public const uint ColorSpaceStudio709 = 8;

    /// <summary>D3D12_FEATURE_VIDEO_DECODE_CONVERSION_SUPPORT and D3D12_FEATURE_VIDEO_DECODE_HISTOGRAM (W1 F5: DecodeFrame1's capability checks).</summary>
    public const uint FeatureDecodeConversionSupport = 3, FeatureDecodeHistogram = 12;

    /// <summary>D3D12_VIDEO_DECODE_CONVERSION_SUPPORT_FLAG_SUPPORTED.</summary>
    public const uint ConversionSupported = 1;

    /// <summary>D3D12_VIDEO_SCALE_SUPPORT_FLAGS: output sizes only at a power-of-two ratio, only even dimensions.</summary>
    public const uint ScalePow2Only = 0x1, ScaleEvenDimensionsOnly = 0x2;

    /// <summary>D3D12_VIDEO_DECODE_HISTOGRAM_COMPONENT_FLAGS: Y (or R), U (G), V (B), A.</summary>
    public const uint HistogramY = 0x1, HistogramU = 0x2, HistogramV = 0x4, HistogramA = 0x8;

    /// <summary>ID3D12VideoDevice::CheckFeatureSupport(D3D12_FEATURE_VIDEO_DECODE_CONVERSION_SUPPORT); false when the call itself fails.</summary>
    public static bool CheckConversionSupport(nint videoDevice, ref FeatureDataVideoDecodeConversionSupport support)
    {
        fixed (FeatureDataVideoDecodeConversionSupport* data = &support)
            return ((delegate* unmanaged<nint, uint, void*, uint, int>)Com.Table(videoDevice)[ID3D12VideoDeviceSlot.CheckFeatureSupport])(
                videoDevice, FeatureDecodeConversionSupport, data, (uint)sizeof(FeatureDataVideoDecodeConversionSupport)) >= 0;
    }

    /// <summary>ID3D12VideoDevice::CheckFeatureSupport(D3D12_FEATURE_VIDEO_DECODE_HISTOGRAM); false when the call itself fails (older runtimes).</summary>
    public static bool CheckHistogramSupport(nint videoDevice, ref FeatureDataVideoDecodeHistogram support)
    {
        fixed (FeatureDataVideoDecodeHistogram* data = &support)
            return ((delegate* unmanaged<nint, uint, void*, uint, int>)Com.Table(videoDevice)[ID3D12VideoDeviceSlot.CheckFeatureSupport])(
                videoDevice, FeatureDecodeHistogram, data, (uint)sizeof(FeatureDataVideoDecodeHistogram)) >= 0;
    }

    /// <summary>
    /// True when a conversion output of <paramref name="width"/> x <paramref name="height"/> is inside <paramref name="scale"/>'s range and
    /// meets its flags (pure; the decode size itself is always allowed: no scaling).
    /// </summary>
    public static bool ScaleAllows(in VideoScaleSupport scale, int decodeWidth, int decodeHeight, int width, int height)
    {
        if (width == decodeWidth && height == decodeHeight)
            return true;
        if (width <= 0 || height <= 0 || width < scale.MinWidth || height < scale.MinHeight || width > scale.MaxWidth || height > scale.MaxHeight)
            return false;
        if ((scale.Flags & ScaleEvenDimensionsOnly) != 0 && ((width | height) & 1) != 0)
            return false;
        if ((scale.Flags & ScalePow2Only) != 0)
        {
            static bool Pow2Ratio(int from, int to) => from == to || (from > to && from % to == 0 && int.IsPow2(from / to)) || (to > from && to % from == 0 && int.IsPow2(to / from));
            return Pow2Ratio(decodeWidth, width) && Pow2Ratio(decodeHeight, height);
        }

        return true;
    }

    /// <summary>
    /// ID3D12VideoDecodeCommandList1::DecodeFrame1: decodes into the reference picture and writes the output picture (conversion: separate
    /// texture, optionally scaled) in one decode.
    /// </summary>
    public static void DecodeFrame1(nint list1, nint decoder, VideoDecodeOutputStreamArguments1* output, VideoDecodeInputStreamArguments* input) =>
        ((delegate* unmanaged<nint, nint, VideoDecodeOutputStreamArguments1*, VideoDecodeInputStreamArguments*, void>)Com.Table(list1)[ID3D12VideoDecodeCommandList1Slot.DecodeFrame1])(list1, decoder, output, input);
}

// ----- d3d12video.h structures (x64 and ARM64 share one layout) -----

/// <summary>D3D12_VIDEO_DECODE_CONFIGURATION: profile, encryption (none), interlace type (none).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VideoDecodeConfiguration
{
    public Guid DecodeProfile;
    public uint BitstreamEncryption;
    public uint InterlaceType;
}

/// <summary>D3D12_FEATURE_DATA_VIDEO_DECODE_SUPPORT (64 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FeatureDataVideoDecodeSupport
{
    public uint NodeIndex;
    public VideoDecodeConfiguration Configuration;
    public uint Width;
    public uint Height;
    public uint DecodeFormat;
    public uint FrameRateNumerator;
    public uint FrameRateDenominator;
    public uint BitRate;
    public uint SupportFlags;
    public uint ConfigurationFlags;
    public uint DecodeTier;
}

/// <summary>D3D12_VIDEO_SCALE_SUPPORT: D3D12_VIDEO_SIZE_RANGE (max, then min) and D3D12_VIDEO_SCALE_SUPPORT_FLAGS (20 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VideoScaleSupport
{
    public uint MaxWidth;
    public uint MaxHeight;
    public uint MinWidth;
    public uint MinHeight;
    public uint Flags;
}

/// <summary>D3D12_FEATURE_DATA_VIDEO_DECODE_CONVERSION_SUPPORT (88 bytes): decode sample, output format, rate, support and scale range.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FeatureDataVideoDecodeConversionSupport
{
    public uint NodeIndex;
    public VideoDecodeConfiguration Configuration;
    public uint DecodeWidth;
    public uint DecodeHeight;
    public uint DecodeFormat;
    public uint DecodeColorSpace;
    public uint OutputFormat;
    public uint OutputColorSpace;
    public uint FrameRateNumerator;
    public uint FrameRateDenominator;
    public uint BitRate;
    public uint SupportFlags;
    public VideoScaleSupport ScaleSupport;
}

/// <summary>D3D12_FEATURE_DATA_VIDEO_DECODE_HISTOGRAM (44 bytes): profile, size and format in; the components, bins and counter depth out.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FeatureDataVideoDecodeHistogram
{
    public uint NodeIndex;
    public Guid DecodeProfile;
    public uint Width;
    public uint Height;
    public uint DecodeFormat;
    public uint Components;
    public uint BinCount;
    public uint CounterBitDepth;
}

/// <summary>D3D12_VIDEO_DECODER_DESC.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VideoDecoderDesc
{
    public uint NodeMask;
    public VideoDecodeConfiguration Configuration;
}

/// <summary>D3D12_VIDEO_DECODER_HEAP_DESC (56 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VideoDecoderHeapDesc
{
    public uint NodeMask;
    public VideoDecodeConfiguration Configuration;
    public uint DecodeWidth;
    public uint DecodeHeight;
    public uint Format;
    public uint FrameRateNumerator;
    public uint FrameRateDenominator;
    public uint BitRate;
    public uint MaxDecodePictureBufferCount;
}

/// <summary>D3D12_VIDEO_DECODE_FRAME_ARGUMENT: type, size, data.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct VideoDecodeFrameArgument
{
    public uint Type;
    public uint Size;
    public void* Data;
}

/// <summary>
/// D3D12_VIDEO_DECODE_INPUT_STREAM_ARGUMENTS (232 bytes): up to ten frame arguments, the reference frames (texture, subresource and heap
/// arrays indexed by DXVA picture index), the compressed bitstream buffer and the decoder heap.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 232)]
internal unsafe struct VideoDecodeInputStreamArguments
{
    [FieldOffset(0)] public uint NumFrameArguments;
    [FieldOffset(8)] public VideoDecodeFrameArgument Argument0;
    [FieldOffset(24)] public VideoDecodeFrameArgument Argument1;
    [FieldOffset(40)] public VideoDecodeFrameArgument Argument2;
    [FieldOffset(168)] public uint NumTexture2Ds;
    [FieldOffset(176)] public nint* Texture2Ds;
    [FieldOffset(184)] public uint* Subresources;
    [FieldOffset(192)] public nint* Heaps;
    [FieldOffset(200)] public nint Bitstream;
    [FieldOffset(208)] public ulong BitstreamOffset;
    [FieldOffset(216)] public ulong BitstreamSize;
    [FieldOffset(224)] public nint Heap;
}

/// <summary>D3D12_VIDEO_DECODE_OUTPUT_STREAM_ARGUMENTS (48 bytes; conversion off).</summary>
[StructLayout(LayoutKind.Explicit, Size = 48)]
internal struct VideoDecodeOutputStreamArguments
{
    [FieldOffset(0)] public nint OutputTexture2D;
    [FieldOffset(8)] public uint OutputSubresource;
    [FieldOffset(16)] public int ConversionEnable;
    [FieldOffset(24)] public nint ConversionReference;
    [FieldOffset(32)] public uint ConversionReferenceSubresource;
    [FieldOffset(36)] public uint OutputColorSpace;
    [FieldOffset(40)] public uint DecodeColorSpace;
}

/// <summary>
/// D3D12_VIDEO_DECODE_OUTPUT_STREAM_ARGUMENTS1 (120 bytes): the output texture, D3D12_VIDEO_DECODE_CONVERSION_ARGUMENTS1 (the reference
/// picture, colour spaces, output size) and four D3D12_VIDEO_DECODE_OUTPUT_HISTOGRAMs (none: left zero).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 120)]
internal struct VideoDecodeOutputStreamArguments1
{
    [FieldOffset(0)] public nint OutputTexture2D;
    [FieldOffset(8)] public uint OutputSubresource;
    [FieldOffset(16)] public int ConversionEnable;
    [FieldOffset(24)] public nint ConversionReference;
    [FieldOffset(32)] public uint ConversionReferenceSubresource;
    [FieldOffset(36)] public uint OutputColorSpace;
    [FieldOffset(40)] public uint DecodeColorSpace;
    [FieldOffset(44)] public uint OutputWidth;
    [FieldOffset(48)] public uint OutputHeight;
}

/// <summary>
/// DXVA_PicParams_VP9 (208 bytes, pack 1) with its DXVA_segmentation_VP9 at 109: picture entries are a 7-bit DPB index (0xFF none).
/// FormatAndPictureInfoFlags: frame_type 0, show_frame 1, error_resilient_mode 2, subsampling_x 3, subsampling_y 4, extra_plane 5,
/// refresh_frame_context 6, frame_parallel_decoding_mode 7, intra_only 8, frame_context_idx 9-10, reset_frame_context 11-12,
/// allow_high_precision_mv 13. ControlInfoFlags: mode_ref_delta_enabled 0, mode_ref_delta_update 1, use_prev_in_find_mv_refs 2.
/// SegmentInfoFlags: enabled 0, update_map 1, temporal_update 2, abs_delta 3.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 208)]
internal unsafe struct DxvaPicParamsVp9
{
    [FieldOffset(0)] public byte CurrPic;
    [FieldOffset(1)] public byte Profile;
    [FieldOffset(2)] public ushort FormatAndPictureInfoFlags;
    [FieldOffset(4)] public uint Width;
    [FieldOffset(8)] public uint Height;
    [FieldOffset(12)] public byte BitDepthMinus8Luma;
    [FieldOffset(13)] public byte BitDepthMinus8Chroma;
    [FieldOffset(14)] public byte InterpFilter;
    [FieldOffset(16)] public fixed byte RefFrameMap[8];
    [FieldOffset(24)] public fixed uint RefFrameCodedWidth[8];
    [FieldOffset(56)] public fixed uint RefFrameCodedHeight[8];
    [FieldOffset(88)] public fixed byte FrameRefs[3];
    [FieldOffset(91)] public fixed sbyte RefFrameSignBias[4];
    [FieldOffset(95)] public sbyte FilterLevel;
    [FieldOffset(96)] public sbyte SharpnessLevel;
    [FieldOffset(97)] public byte ControlInfoFlags;
    [FieldOffset(98)] public fixed sbyte RefDeltas[4];
    [FieldOffset(102)] public fixed sbyte ModeDeltas[2];
    [FieldOffset(104)] public short BaseQindex;
    [FieldOffset(106)] public sbyte YDcDeltaQ;
    [FieldOffset(107)] public sbyte UvDcDeltaQ;
    [FieldOffset(108)] public sbyte UvAcDeltaQ;
    [FieldOffset(109)] public byte SegmentInfoFlags;
    [FieldOffset(110)] public fixed byte SegmentTreeProbs[7];
    [FieldOffset(117)] public fixed byte SegmentPredProbs[3];
    [FieldOffset(120)] public fixed short SegmentFeatureData[32];
    [FieldOffset(184)] public fixed byte SegmentFeatureMask[8];
    [FieldOffset(192)] public byte Log2TileCols;
    [FieldOffset(193)] public byte Log2TileRows;
    [FieldOffset(194)] public ushort UncompressedHeaderSizeByteAligned;
    [FieldOffset(196)] public ushort FirstPartitionSize;
    [FieldOffset(204)] public uint StatusReportFeedbackNumber;
}

// ----- dxva.h structures (#pragma pack(1)) -----

/// <summary>DXVA_PicParams_H264 (1040 bytes).</summary>
[StructLayout(LayoutKind.Explicit, Size = 1040)]
internal unsafe struct DxvaPicParamsH264
{
    [FieldOffset(0)] public ushort FrameWidthInMbsMinus1;
    [FieldOffset(2)] public ushort FrameHeightInMbsMinus1;
    [FieldOffset(4)] public byte CurrPic;
    [FieldOffset(5)] public byte NumRefFrames;
    [FieldOffset(6)] public ushort BitFields;
    [FieldOffset(8)] public byte BitDepthLumaMinus8;
    [FieldOffset(9)] public byte BitDepthChromaMinus8;
    [FieldOffset(10)] public ushort Reserved16Bits;
    [FieldOffset(12)] public uint StatusReportFeedbackNumber;
    [FieldOffset(16)] public fixed byte RefFrameList[16];
    [FieldOffset(32)] public fixed int CurrFieldOrderCnt[2];
    [FieldOffset(40)] public fixed int FieldOrderCntList[32];
    [FieldOffset(168)] public sbyte PicInitQsMinus26;
    [FieldOffset(169)] public sbyte ChromaQpIndexOffset;
    [FieldOffset(170)] public sbyte SecondChromaQpIndexOffset;
    [FieldOffset(171)] public byte ContinuationFlag;
    [FieldOffset(172)] public sbyte PicInitQpMinus26;
    [FieldOffset(173)] public byte NumRefIdxL0ActiveMinus1;
    [FieldOffset(174)] public byte NumRefIdxL1ActiveMinus1;
    [FieldOffset(176)] public fixed ushort FrameNumList[16];
    [FieldOffset(208)] public uint UsedForReferenceFlags;
    [FieldOffset(212)] public ushort NonExistingFrameFlags;
    [FieldOffset(214)] public ushort FrameNum;
    [FieldOffset(216)] public byte Log2MaxFrameNumMinus4;
    [FieldOffset(217)] public byte PicOrderCntType;
    [FieldOffset(218)] public byte Log2MaxPicOrderCntLsbMinus4;
    [FieldOffset(219)] public byte DeltaPicOrderAlwaysZeroFlag;
    [FieldOffset(220)] public byte Direct8x8InferenceFlag;
    [FieldOffset(221)] public byte EntropyCodingModeFlag;
    [FieldOffset(222)] public byte PicOrderPresentFlag;
    [FieldOffset(223)] public byte NumSliceGroupsMinus1;
    [FieldOffset(224)] public byte SliceGroupMapType;
    [FieldOffset(225)] public byte DeblockingFilterControlPresentFlag;
    [FieldOffset(226)] public byte RedundantPicCntPresentFlag;
    [FieldOffset(228)] public ushort SliceGroupChangeRateMinus1;
}

/// <summary>DXVA_Qmatrix_H264 (224 bytes): six 4x4 and two 8x8 lists, in coded (zig-zag) order.</summary>
[StructLayout(LayoutKind.Sequential, Size = 224)]
internal unsafe struct DxvaQmatrixH264
{
    public fixed byte ScalingLists4x4[96];
    public fixed byte ScalingLists8x8[128];
}

/// <summary>DXVA_Slice_H264_Short / DXVA_Slice_HEVC_Short (10 bytes): where a slice NAL unit (start code included) sits in the bitstream.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 10)]
internal struct DxvaSliceShort
{
    public uint BSNALunitDataLocation;
    public uint SliceBytesInBuffer;
    public ushort BadSliceChopping;
}

/// <summary>DXVA_PicParams_HEVC (232 bytes).</summary>
[StructLayout(LayoutKind.Explicit, Size = 232)]
internal unsafe struct DxvaPicParamsHevc
{
    [FieldOffset(0)] public ushort PicWidthInMinCbsY;
    [FieldOffset(2)] public ushort PicHeightInMinCbsY;
    [FieldOffset(4)] public ushort FormatAndSequenceInfoFlags;
    [FieldOffset(6)] public byte CurrPic;
    [FieldOffset(7)] public byte SpsMaxDecPicBufferingMinus1;
    [FieldOffset(8)] public byte Log2MinLumaCodingBlockSizeMinus3;
    [FieldOffset(9)] public byte Log2DiffMaxMinLumaCodingBlockSize;
    [FieldOffset(10)] public byte Log2MinTransformBlockSizeMinus2;
    [FieldOffset(11)] public byte Log2DiffMaxMinTransformBlockSize;
    [FieldOffset(12)] public byte MaxTransformHierarchyDepthInter;
    [FieldOffset(13)] public byte MaxTransformHierarchyDepthIntra;
    [FieldOffset(14)] public byte NumShortTermRefPicSets;
    [FieldOffset(15)] public byte NumLongTermRefPicsSps;
    [FieldOffset(16)] public byte NumRefIdxL0DefaultActiveMinus1;
    [FieldOffset(17)] public byte NumRefIdxL1DefaultActiveMinus1;
    [FieldOffset(18)] public sbyte InitQpMinus26;
    [FieldOffset(19)] public byte NumDeltaPocsOfRefRpsIdx;
    [FieldOffset(20)] public ushort NumBitsForShortTermRpsInSlice;
    [FieldOffset(24)] public uint CodingParamToolFlags;
    [FieldOffset(28)] public uint CodingSettingPicturePropertyFlags;
    [FieldOffset(32)] public sbyte PpsCbQpOffset;
    [FieldOffset(33)] public sbyte PpsCrQpOffset;
    [FieldOffset(34)] public byte NumTileColumnsMinus1;
    [FieldOffset(35)] public byte NumTileRowsMinus1;
    [FieldOffset(36)] public fixed ushort ColumnWidthMinus1[19];
    [FieldOffset(74)] public fixed ushort RowHeightMinus1[21];
    [FieldOffset(116)] public byte DiffCuQpDeltaDepth;
    [FieldOffset(117)] public sbyte PpsBetaOffsetDiv2;
    [FieldOffset(118)] public sbyte PpsTcOffsetDiv2;
    [FieldOffset(119)] public byte Log2ParallelMergeLevelMinus2;
    [FieldOffset(120)] public int CurrPicOrderCntVal;
    [FieldOffset(124)] public fixed byte RefPicList[15];
    [FieldOffset(140)] public fixed int PicOrderCntValList[15];
    [FieldOffset(200)] public fixed byte RefPicSetStCurrBefore[8];
    [FieldOffset(208)] public fixed byte RefPicSetStCurrAfter[8];
    [FieldOffset(216)] public fixed byte RefPicSetLtCurr[8];
    [FieldOffset(228)] public uint StatusReportFeedbackNumber;
}

/// <summary>DXVA_Qmatrix_HEVC (1000 bytes): lists in coded (up-right diagonal) order, then the 16x16 and 32x32 DC values.</summary>
[StructLayout(LayoutKind.Sequential, Size = 1000)]
internal unsafe struct DxvaQmatrixHevc
{
    public fixed byte ScalingLists0[96];
    public fixed byte ScalingLists1[384];
    public fixed byte ScalingLists2[384];
    public fixed byte ScalingLists3[128];
    public fixed byte DcCoefSizeId2[6];
    public fixed byte DcCoefSizeId3[2];
}

// ----- Bitstream: NAL units, emulation prevention, Exp-Golomb -----

/// <summary>Splits an access unit into NAL units: Annex B (start codes) or length-prefixed (avcC / hvcC, 4-byte sizes).</summary>
internal static class NalUnits
{
    /// <summary>True when the buffer starts with a 3- or 4-byte start code.</summary>
    public static bool IsAnnexB(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 0 && data[1] == 0 && (data[2] == 1 || data[2] == 0 && data[3] == 1);

    /// <summary>
    /// The next NAL unit at or after <paramref name="at"/> (payload without start code or length); false when none is left. Malformed
    /// length prefixes end the scan.
    /// </summary>
    public static bool Next(ReadOnlySpan<byte> data, bool annexB, ref int at, out int start, out int length)
    {
        (start, length) = (0, 0);
        if (!annexB)
        {
            if (at + 4 > data.Length)
                return false;
            var size = (data[at] << 24) | (data[at + 1] << 16) | (data[at + 2] << 8) | data[at + 3];
            if (size <= 0 || at + 4 + size > data.Length)
                return false;
            (start, length) = (at + 4, size);
            at += 4 + size;
            return true;
        }

        var begin = FindStart(data, at);
        if (begin < 0)
            return false;
        start = begin;
        var end = FindStart(data, begin);
        var stop = end < 0 ? data.Length : end - 3;

        // A 4-byte start code's leading zero belongs to the next prefix, and trailing zero bytes are not part of the NAL unit.
        while (stop > start && data[stop - 1] == 0)
            stop--;
        length = stop - start;
        at = end < 0 ? data.Length : end - 3;
        return length > 0 || end >= 0 && Next(data, annexB, ref at, out start, out length);
    }

    // Index just past the next 00 00 01 at or after from; -1 when none.
    private static int FindStart(ReadOnlySpan<byte> data, int from)
    {
        for (var i = Math.Max(from, 0); i + 2 < data.Length; i++)
        {
            if (data[i + 2] > 1)
            {
                i += 2;
                continue;
            }

            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
                return i + 3;
        }

        return -1;
    }

    /// <summary>Copies a NAL unit's RBSP (emulation prevention bytes removed) into <paramref name="into"/>; returns its length.</summary>
    public static int Unescape(ReadOnlySpan<byte> nal, Span<byte> into)
    {
        var count = 0;
        var zeros = 0;
        for (var i = 0; i < nal.Length && count < into.Length; i++)
        {
            var b = nal[i];
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }

            into[count++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }

        return count;
    }
}

/// <summary>An RBSP bit reader (u(n), ue(v), se(v)); reads past the end yield zeros and set <see cref="Failed"/>.</summary>
internal ref struct RbspReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private int _bit;

    public readonly int Position => _bit;

    public bool Failed { get; private set; }

    public uint Bit()
    {
        var index = _bit >> 3;
        if (index >= _data.Length)
        {
            Failed = true;
            _bit++;
            return 0;
        }

        var value = (uint)(_data[index] >> (7 - (_bit & 7))) & 1u;
        _bit++;
        return value;
    }

    public bool Flag() => Bit() != 0;

    public uint U(int bits)
    {
        uint value = 0;
        for (var i = 0; i < bits; i++)
            value = (value << 1) | Bit();
        return value;
    }

    public void Skip(int bits)
    {
        _bit += bits;
        if (_bit > _data.Length * 8)
            Failed = true;
    }

    public uint Ue()
    {
        var zeros = 0;
        while (Bit() == 0)
        {
            if (++zeros > 31 || Failed)
            {
                Failed = true;
                return 0;
            }
        }

        return zeros == 0 ? 0 : (uint)((1L << zeros) - 1 + U(zeros));
    }

    public int Se()
    {
        var k = Ue();
        return (k & 1) != 0 ? (int)((k + 1) / 2) : -(int)(k / 2);
    }

    /// <summary>more_rbsp_data(): bits remain before the rbsp_stop_one_bit.</summary>
    public readonly bool MoreData()
    {
        var last = _data.Length - 1;
        while (last >= 0 && _data[last] == 0)
            last--;
        if (last < 0)
            return false;
        var stop = last * 8 + 7 - BitOperations.TrailingZeroCount((uint)_data[last]);
        return _bit < stop;
    }

    public static int CeilLog2(int value) => value <= 1 ? 0 : 32 - BitOperations.LeadingZeroCount((uint)(value - 1));
}

// ----- H.264 (ITU-T H.264 7.3.2, 7.3.3) -----

internal sealed class H264Sps
{
    public int Id, ProfileIdc, LevelIdc, ChromaFormatIdc = 1, BitDepthLuma = 8, BitDepthChroma = 8;
    public bool Constraint3, SeparateColourPlane, ScalingMatrixPresent;
    public int Log2MaxFrameNum, PocType, Log2MaxPocLsb, OffsetForNonRefPic, OffsetForTopToBottomField, MaxNumRefFrames;
    public bool DeltaPicOrderAlwaysZero, GapsInFrameNumAllowed, FrameMbsOnly, MbAdaptiveFrameField, Direct8x8Inference;
    public int[] OffsetForRefFrame = [];
    public int WidthInMbs, HeightInMapUnits, CropLeft, CropRight, CropTop, CropBottom;

    /// <summary>VUI bitstream restriction: max_num_reorder_frames and max_dec_frame_buffering; -1 when absent.</summary>
    public int MaxNumReorderFrames = -1, MaxDecFrameBuffering = -1;

    /// <summary>Lists 0-5 (4x4) and 6-7 (8x8 luma intra / inter), coded order; flat when no matrix is sent.</summary>
    public readonly byte[][] Scaling = H264Scaling.Flat();

    public int CodedWidth => WidthInMbs * 16;

    public int CodedHeight => (FrameMbsOnly ? 1 : 2) * HeightInMapUnits * 16;

    public int MaxFrameNum => 1 << Log2MaxFrameNum;

    public static H264Sps? Parse(ReadOnlySpan<byte> rbsp)
    {
        var r = new RbspReader(rbsp);
        r.Skip(8); // NAL header
        var sps = new H264Sps { ProfileIdc = (int)r.U(8) };
        var constraints = r.U(8);
        sps.Constraint3 = (constraints & 0x10) != 0;
        sps.LevelIdc = (int)r.U(8);
        sps.Id = (int)r.Ue();
        if (sps.Id > 31)
            return null;
        if (sps.ProfileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            sps.ChromaFormatIdc = (int)r.Ue();
            if (sps.ChromaFormatIdc == 3)
                sps.SeparateColourPlane = r.Flag();
            sps.BitDepthLuma = 8 + (int)r.Ue();
            sps.BitDepthChroma = 8 + (int)r.Ue();
            _ = r.Flag(); // qpprime_y_zero_transform_bypass_flag
            sps.ScalingMatrixPresent = r.Flag();
            if (sps.ScalingMatrixPresent)
                H264Scaling.ParseSps(ref r, sps.Scaling, sps.ChromaFormatIdc != 3 ? 8 : 12);
        }

        sps.Log2MaxFrameNum = (int)r.Ue() + 4;
        sps.PocType = (int)r.Ue();
        if (sps.PocType == 0)
        {
            sps.Log2MaxPocLsb = (int)r.Ue() + 4;
        }
        else if (sps.PocType == 1)
        {
            sps.DeltaPicOrderAlwaysZero = r.Flag();
            sps.OffsetForNonRefPic = r.Se();
            sps.OffsetForTopToBottomField = r.Se();
            var cycle = (int)r.Ue();
            if (cycle > 255)
                return null;
            sps.OffsetForRefFrame = new int[cycle];
            for (var i = 0; i < cycle; i++)
                sps.OffsetForRefFrame[i] = r.Se();
        }

        sps.MaxNumRefFrames = (int)r.Ue();
        sps.GapsInFrameNumAllowed = r.Flag();
        sps.WidthInMbs = (int)r.Ue() + 1;
        sps.HeightInMapUnits = (int)r.Ue() + 1;
        sps.FrameMbsOnly = r.Flag();
        if (!sps.FrameMbsOnly)
            sps.MbAdaptiveFrameField = r.Flag();
        sps.Direct8x8Inference = r.Flag();
        if (r.Flag())
        {
            var (unitX, unitY) = sps.ChromaFormatIdc switch { 1 => (2, 2), 2 => (2, 1), _ => (1, 1) };
            unitY *= sps.FrameMbsOnly ? 1 : 2;
            sps.CropLeft = (int)r.Ue() * unitX;
            sps.CropRight = (int)r.Ue() * unitX;
            sps.CropTop = (int)r.Ue() * unitY;
            sps.CropBottom = (int)r.Ue() * unitY;
        }

        if (r.Flag())
            ParseVui(ref r, sps);
        return r.Failed || sps.Log2MaxFrameNum > 16 || sps.WidthInMbs > 1024 || sps.HeightInMapUnits > 1024 ? null : sps;
    }

    private static void ParseVui(ref RbspReader r, H264Sps sps)
    {
        if (r.Flag() && r.U(8) == 255)
            r.Skip(32); // sar_width, sar_height
        if (r.Flag())
            _ = r.Flag(); // overscan_appropriate_flag
        if (r.Flag())
        {
            r.Skip(4); // video_format, video_full_range_flag
            if (r.Flag())
                r.Skip(24); // colour primaries, transfer, matrix
        }

        if (r.Flag())
        {
            _ = r.Ue();
            _ = r.Ue();
        }

        if (r.Flag())
            r.Skip(65); // num_units_in_tick, time_scale, fixed_frame_rate_flag
        var nal = r.Flag();
        if (nal)
            SkipHrd(ref r);
        var vcl = r.Flag();
        if (vcl)
            SkipHrd(ref r);
        if (nal || vcl)
            _ = r.Flag(); // low_delay_hrd_flag
        _ = r.Flag(); // pic_struct_present_flag
        if (r.Flag())
        {
            _ = r.Flag();
            for (var i = 0; i < 4; i++)
                _ = r.Ue();
            var reorder = (int)r.Ue();
            var buffering = (int)r.Ue();
            if (!r.Failed && reorder <= 16 && buffering <= 16)
                (sps.MaxNumReorderFrames, sps.MaxDecFrameBuffering) = (reorder, buffering);
        }
    }

    private static void SkipHrd(ref RbspReader r)
    {
        var count = (int)r.Ue() + 1;
        r.Skip(8);
        for (var i = 0; i < count && i < 32 && !r.Failed; i++)
        {
            _ = r.Ue();
            _ = r.Ue();
            _ = r.Flag();
        }

        r.Skip(20);
    }
}

internal sealed class H264Pps
{
    public int Id, SpsId, NumSliceGroups, NumRefIdxL0Default, NumRefIdxL1Default, WeightedBipredIdc, PicInitQp, PicInitQs;
    public int ChromaQpIndexOffset, SecondChromaQpIndexOffset;
    public bool EntropyCoding, BottomFieldPicOrderPresent, WeightedPred, DeblockingFilterControlPresent, ConstrainedIntraPred;
    public bool RedundantPicCntPresent, Transform8x8Mode;

    /// <summary>The lists in force for pictures using this PPS (its own, else its SPS's), coded order.</summary>
    public byte[][] Scaling = H264Scaling.Flat();

    public static H264Pps? Parse(ReadOnlySpan<byte> rbsp, H264Sps?[] spss)
    {
        var r = new RbspReader(rbsp);
        r.Skip(8);
        var pps = new H264Pps { Id = (int)r.Ue(), SpsId = (int)r.Ue() };
        if (pps.Id > 255 || pps.SpsId > 31 || spss[pps.SpsId] is not { } sps)
            return null;
        pps.EntropyCoding = r.Flag();
        pps.BottomFieldPicOrderPresent = r.Flag();
        pps.NumSliceGroups = (int)r.Ue() + 1;
        if (pps.NumSliceGroups > 1)
            return pps; // FMO (Baseline / Extended only): not decoded natively
        pps.NumRefIdxL0Default = (int)r.Ue() + 1;
        pps.NumRefIdxL1Default = (int)r.Ue() + 1;
        pps.WeightedPred = r.Flag();
        pps.WeightedBipredIdc = (int)r.U(2);
        pps.PicInitQp = 26 + r.Se();
        pps.PicInitQs = 26 + r.Se();
        pps.ChromaQpIndexOffset = r.Se();
        pps.DeblockingFilterControlPresent = r.Flag();
        pps.ConstrainedIntraPred = r.Flag();
        pps.RedundantPicCntPresent = r.Flag();
        pps.SecondChromaQpIndexOffset = pps.ChromaQpIndexOffset;
        pps.Scaling = H264Scaling.Copy(sps.Scaling);
        if (r.MoreData())
        {
            pps.Transform8x8Mode = r.Flag();
            if (r.Flag())
                H264Scaling.ParsePps(ref r, pps.Scaling, sps, 6 + (pps.Transform8x8Mode ? sps.ChromaFormatIdc != 3 ? 2 : 6 : 0));
            pps.SecondChromaQpIndexOffset = r.Se();
        }

        return r.Failed ? null : pps;
    }
}

/// <summary>H.264 scaling lists (7.3.2.1.1.1, Tables 7-2 to 7-4), kept in coded order as DXVA takes them.</summary>
internal static class H264Scaling
{
    private static readonly byte[] Intra4 = [6, 13, 13, 20, 20, 20, 28, 28, 28, 28, 32, 32, 32, 37, 37, 42];
    private static readonly byte[] Inter4 = [10, 14, 14, 20, 20, 20, 24, 24, 24, 24, 27, 27, 27, 30, 30, 34];

    private static readonly byte[] Intra8 =
    [
        6, 10, 10, 13, 11, 13, 16, 16, 16, 16, 18, 18, 18, 18, 18, 23, 23, 23, 23, 23, 23, 25, 25, 25, 25, 25, 25, 25, 27, 27, 27, 27,
        27, 27, 27, 27, 29, 29, 29, 29, 29, 29, 29, 31, 31, 31, 31, 31, 31, 33, 33, 33, 33, 33, 36, 36, 36, 36, 38, 38, 38, 40, 40, 42,
    ];

    private static readonly byte[] Inter8 =
    [
        9, 13, 13, 15, 13, 15, 17, 17, 17, 17, 19, 19, 19, 19, 19, 21, 21, 21, 21, 21, 21, 22, 22, 22, 22, 22, 22, 22, 24, 24, 24, 24,
        24, 24, 24, 24, 25, 25, 25, 25, 25, 25, 25, 27, 27, 27, 27, 27, 27, 28, 28, 28, 28, 28, 30, 30, 30, 30, 32, 32, 32, 33, 33, 35,
    ];

    public static byte[][] Flat()
    {
        var lists = new byte[8][];
        for (var i = 0; i < 8; i++)
            Array.Fill(lists[i] = new byte[i < 6 ? 16 : 64], (byte)16);
        return lists;
    }

    public static byte[][] Copy(byte[][] from) => [.. from.Select(l => (byte[])l.Clone())];

    private static byte[] Default(int i) => i < 6 ? i < 3 ? Intra4 : Inter4 : (i - 6) % 2 == 0 ? Intra8 : Inter8;

    // One list; false when it signals "use the default".
    private static bool ParseList(ref RbspReader r, Span<byte> list)
    {
        int last = 8, next = 8;
        for (var j = 0; j < list.Length; j++)
        {
            if (next != 0)
            {
                next = (last + r.Se() + 256) % 256;
                if (j == 0 && next == 0)
                    return false;
            }

            list[j] = (byte)(next == 0 ? last : next);
            last = list[j];
        }

        return true;
    }

    // Lists beyond the two 8x8 luma ones (4:4:4 chroma 8x8) are parsed and dropped: 4:4:4 is not decoded natively.
    private static void ParseOne(ref RbspReader r, byte[][] lists, int i, bool fallbackB, byte[][]? sps)
    {
        var list = i < 8 ? lists[i] : new byte[64];
        if (r.Flag())
        {
            if (!ParseList(ref r, list.AsSpan(0, i < 6 ? 16 : 64)))
                Default(i).CopyTo(list);
        }
        else if (i < 8)
        {
            if (i is 0 or 3 or 6 or 7)
                (fallbackB && sps is not null ? sps[i] : Default(i)).CopyTo(list);
            else
                lists[i - 1].CopyTo(list);
        }
    }

    public static void ParseSps(ref RbspReader r, byte[][] lists, int count)
    {
        for (var i = 0; i < count; i++)
            ParseOne(ref r, lists, i, false, null);
    }

    public static void ParsePps(ref RbspReader r, byte[][] lists, H264Sps sps, int count)
    {
        var spsLists = H264Scaling.Copy(sps.Scaling);
        for (var i = 0; i < count; i++)
            ParseOne(ref r, lists, i, sps.ScalingMatrixPresent, spsLists);
    }
}

/// <summary>What the decoder needs of an H.264 slice header (7.3.3): picture identity, POC inputs and reference marking.</summary>
internal sealed class H264Slice
{
    public int NalType, NalRefIdc, FirstMb, SliceType, PpsId, FrameNum, IdrPicId, PocLsb, DeltaPocBottom, DeltaPoc0, DeltaPoc1, RedundantPicCnt;
    public bool FieldPic, NoOutputOfPriorPics, LongTermReference, AdaptiveMarking;

    /// <summary>memory_management_control_operation entries: (operation, difference_of_pic_nums_minus1 or long_term_pic_num, long_term_frame_idx or max plus 1).</summary>
    public readonly List<(int Op, int A, int B)> Mmco = [];

    public bool IsIdr => NalType == 5;

    public bool IsIntra => SliceType % 5 is 2 or 4;

    public bool HasMmco5 => Mmco.Exists(m => m.Op == 5);

    public static H264Slice? Parse(ReadOnlySpan<byte> rbsp, H264Pps?[] ppss, H264Sps?[] spss)
    {
        var r = new RbspReader(rbsp);
        var header = r.U(8);
        var slice = new H264Slice { NalRefIdc = (int)(header >> 5) & 3, NalType = (int)header & 31 };
        slice.FirstMb = (int)r.Ue();
        slice.SliceType = (int)r.Ue();
        slice.PpsId = (int)r.Ue();
        if (slice.SliceType > 9 || slice.PpsId > 255 || ppss[slice.PpsId] is not { } pps || spss[pps.SpsId] is not { } sps)
            return null;
        if (sps.SeparateColourPlane)
            r.Skip(2);
        slice.FrameNum = (int)r.U(sps.Log2MaxFrameNum);
        if (!sps.FrameMbsOnly)
        {
            slice.FieldPic = r.Flag();
            if (slice.FieldPic)
                return slice; // field pictures: not decoded natively (the caller falls back)
        }

        if (slice.IsIdr)
            slice.IdrPicId = (int)r.Ue();
        if (sps.PocType == 0)
        {
            slice.PocLsb = (int)r.U(sps.Log2MaxPocLsb);
            if (pps.BottomFieldPicOrderPresent)
                slice.DeltaPocBottom = r.Se();
        }
        else if (sps.PocType == 1 && !sps.DeltaPicOrderAlwaysZero)
        {
            slice.DeltaPoc0 = r.Se();
            if (pps.BottomFieldPicOrderPresent)
                slice.DeltaPoc1 = r.Se();
        }

        if (pps.RedundantPicCntPresent)
            slice.RedundantPicCnt = (int)r.Ue();
        var kind = slice.SliceType % 5;
        if (kind == 1)
            _ = r.Flag(); // direct_spatial_mv_pred_flag
        var (l0, l1) = (pps.NumRefIdxL0Default, pps.NumRefIdxL1Default);
        if (kind is 0 or 1 or 3 && r.Flag())
        {
            l0 = (int)r.Ue() + 1;
            if (kind == 1)
                l1 = (int)r.Ue() + 1;
        }

        if (kind is not (2 or 4))
        {
            SkipModification(ref r);
            if (kind == 1)
                SkipModification(ref r);
        }

        if (pps.WeightedPred && kind is 0 or 3 || pps.WeightedBipredIdc == 1 && kind == 1)
            SkipWeights(ref r, sps.SeparateColourPlane ? 0 : sps.ChromaFormatIdc, l0, kind == 1 ? l1 : 0);
        if (slice.NalRefIdc != 0)
        {
            if (slice.IsIdr)
            {
                slice.NoOutputOfPriorPics = r.Flag();
                slice.LongTermReference = r.Flag();
            }
            else if (slice.AdaptiveMarking = r.Flag())
            {
                for (var guard = 0; guard < 66; guard++)
                {
                    var op = (int)r.Ue();
                    if (op == 0 || r.Failed)
                        break;
                    var a = op is 1 or 3 ? (int)r.Ue() : op == 2 ? (int)r.Ue() : 0;
                    var b = op is 3 or 6 or 4 ? (int)r.Ue() : 0;
                    slice.Mmco.Add((op, a, b));
                }
            }
        }

        return r.Failed ? null : slice;
    }

    private static void SkipModification(ref RbspReader r)
    {
        if (!r.Flag())
            return;
        for (var guard = 0; guard < 66 && !r.Failed; guard++)
        {
            var idc = r.Ue();
            if (idc == 3)
                return;
            _ = r.Ue();
        }
    }

    private static void SkipWeights(ref RbspReader r, int chromaArrayType, int l0, int l1)
    {
        _ = r.Ue();
        if (chromaArrayType != 0)
            _ = r.Ue();
        foreach (var count in (ReadOnlySpan<int>)[l0, l1])
        {
            for (var i = 0; i < count && !r.Failed; i++)
            {
                if (r.Flag())
                {
                    _ = r.Se();
                    _ = r.Se();
                }

                if (chromaArrayType != 0 && r.Flag())
                {
                    for (var j = 0; j < 4; j++)
                        _ = r.Se();
                }
            }
        }
    }
}

// ----- HEVC (ITU-T H.265 7.3.2, 7.3.6, 7.3.7) -----

/// <summary>A short-term reference picture set (7.4.8): negative then positive POC deltas and whether the current picture uses each.</summary>
internal sealed class HevcRps
{
    public int NumNegative, NumPositive;
    public readonly int[] Delta0 = new int[16], Delta1 = new int[16];
    public readonly bool[] Used0 = new bool[16], Used1 = new bool[16];

    public int NumDeltaPocs => NumNegative + NumPositive;

    /// <summary>st_ref_pic_set(index); <paramref name="sets"/> holds the SPS's sets (inter prediction refers to one of them).</summary>
    public static HevcRps? Parse(ref RbspReader r, int index, int count, HevcRps[] sets, out int refNumDeltaPocs)
    {
        refNumDeltaPocs = 0;
        var rps = new HevcRps();
        if (index != 0 && r.Flag())
        {
            var deltaIdx = index == count ? (int)r.Ue() + 1 : 1;
            if (deltaIdx > index)
                return null;
            var reference = sets[index - deltaIdx];
            var sign = r.Flag();
            var deltaRps = (sign ? -1 : 1) * ((int)r.Ue() + 1);
            var n = reference.NumDeltaPocs;
            Span<bool> used = stackalloc bool[33];
            Span<bool> useDelta = stackalloc bool[33];
            for (var j = 0; j <= n; j++)
            {
                used[j] = r.Flag();
                useDelta[j] = used[j] || r.Flag();
            }

            refNumDeltaPocs = index == count ? n : 0;
            var i = 0;
            for (var j = reference.NumPositive - 1; j >= 0; j--)
            {
                var d = reference.Delta1[j] + deltaRps;
                if (d < 0 && useDelta[reference.NumNegative + j] && i < 16)
                    (rps.Delta0[i], rps.Used0[i++]) = (d, used[reference.NumNegative + j]);
            }

            if (deltaRps < 0 && useDelta[n] && i < 16)
                (rps.Delta0[i], rps.Used0[i++]) = (deltaRps, used[n]);
            for (var j = 0; j < reference.NumNegative; j++)
            {
                var d = reference.Delta0[j] + deltaRps;
                if (d < 0 && useDelta[j] && i < 16)
                    (rps.Delta0[i], rps.Used0[i++]) = (d, used[j]);
            }

            rps.NumNegative = i;
            i = 0;
            for (var j = reference.NumNegative - 1; j >= 0; j--)
            {
                var d = reference.Delta0[j] + deltaRps;
                if (d > 0 && useDelta[j] && i < 16)
                    (rps.Delta1[i], rps.Used1[i++]) = (d, used[j]);
            }

            if (deltaRps > 0 && useDelta[n] && i < 16)
                (rps.Delta1[i], rps.Used1[i++]) = (deltaRps, used[n]);
            for (var j = 0; j < reference.NumPositive; j++)
            {
                var d = reference.Delta1[j] + deltaRps;
                if (d > 0 && useDelta[reference.NumNegative + j] && i < 16)
                    (rps.Delta1[i], rps.Used1[i++]) = (d, used[reference.NumNegative + j]);
            }

            rps.NumPositive = i;
            return rps;
        }

        rps.NumNegative = (int)r.Ue();
        rps.NumPositive = (int)r.Ue();
        if (rps.NumNegative > 16 || rps.NumPositive > 16 || rps.NumDeltaPocs > 16)
            return null;
        var poc = 0;
        for (var i = 0; i < rps.NumNegative; i++)
        {
            poc -= (int)r.Ue() + 1;
            (rps.Delta0[i], rps.Used0[i]) = (poc, r.Flag());
        }

        poc = 0;
        for (var i = 0; i < rps.NumPositive; i++)
        {
            poc += (int)r.Ue() + 1;
            (rps.Delta1[i], rps.Used1[i]) = (poc, r.Flag());
        }

        return rps;
    }
}

/// <summary>HEVC scaling lists (7.3.4, Tables 7-5 and 7-6) in coded order: [sizeId][matrixId] (16 or 64 values) and the DC values.</summary>
internal sealed class HevcScaling
{
    private static readonly byte[] Intra =
    [
        16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 17, 16, 17, 16, 17, 18, 17, 18, 18, 17, 18, 21, 19, 20, 21, 20, 19, 21, 24, 22, 22, 24,
        24, 22, 22, 24, 25, 25, 27, 30, 27, 25, 25, 29, 31, 35, 35, 31, 29, 36, 41, 44, 41, 36, 47, 54, 54, 47, 65, 70, 65, 88, 88, 115,
    ];

    private static readonly byte[] Inter =
    [
        16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 17, 17, 17, 17, 17, 18, 18, 18, 18, 18, 18, 20, 20, 20, 20, 20, 20, 20, 24, 24, 24, 24,
        24, 24, 24, 24, 25, 25, 25, 25, 25, 25, 25, 28, 28, 28, 28, 28, 28, 33, 33, 33, 33, 33, 41, 41, 41, 41, 54, 54, 54, 71, 71, 91,
    ];

    public readonly byte[][][] Lists = [.. Enumerable.Range(0, 4).Select(s => Enumerable.Range(0, 6).Select(_ => new byte[s == 0 ? 16 : 64]).ToArray())];
    public readonly byte[][] Dc = [new byte[6], new byte[6]];

    /// <summary>The default lists (scaling_list_enabled_flag without data).</summary>
    public static HevcScaling Defaults()
    {
        var scaling = new HevcScaling();
        for (var size = 0; size < 4; size++)
        {
            for (var matrix = 0; matrix < 6; matrix++)
                scaling.SetDefault(size, matrix);
        }

        return scaling;
    }

    private void SetDefault(int size, int matrix)
    {
        if (size == 0)
            Array.Fill(Lists[0][matrix], (byte)16);
        else
            (matrix < 3 ? Intra : Inter).CopyTo(Lists[size][matrix], 0);
        if (size >= 2)
            Dc[size - 2][matrix] = 16;
    }

    public static HevcScaling? Parse(ref RbspReader r)
    {
        var scaling = Defaults();
        for (var size = 0; size < 4; size++)
        {
            for (var matrix = 0; matrix < 6; matrix += size == 3 ? 3 : 1)
            {
                if (!r.Flag())
                {
                    var delta = (int)r.Ue() * (size == 3 ? 3 : 1);
                    if (delta > matrix)
                        return null;
                    if (delta == 0)
                    {
                        scaling.SetDefault(size, matrix);
                    }
                    else
                    {
                        scaling.Lists[size][matrix - delta].CopyTo(scaling.Lists[size][matrix], 0);
                        if (size >= 2)
                            scaling.Dc[size - 2][matrix] = scaling.Dc[size - 2][matrix - delta];
                    }

                    continue;
                }

                var next = 8;
                if (size > 1)
                {
                    next = r.Se() + 8;
                    scaling.Dc[size - 2][matrix] = (byte)Math.Clamp(next, 1, 255);
                }

                var list = scaling.Lists[size][matrix];
                for (var i = 0; i < list.Length; i++)
                {
                    next = (next + r.Se() + 256) % 256;
                    list[i] = (byte)next;
                }
            }
        }

        // 32x32 chroma lists (chroma_format_idc 3 only) follow their 16x16 counterparts.
        for (var matrix = 1; matrix < 6; matrix++)
        {
            if (matrix != 3)
            {
                scaling.Lists[2][matrix].CopyTo(scaling.Lists[3][matrix], 0);
                scaling.Dc[1][matrix] = scaling.Dc[0][matrix];
            }
        }

        return r.Failed ? null : scaling;
    }
}

internal sealed class HevcSps
{
    public int Id, MaxSubLayers, ProfileIdc, ChromaFormatIdc, Width, Height, BitDepthLuma, BitDepthChroma, Log2MaxPocLsb;
    public int ConfLeft, ConfRight, ConfTop, ConfBottom;
    public int MaxDecPicBuffering, MaxNumReorder, MaxLatencyIncreasePlus1;
    public int Log2MinCb, Log2DiffMaxMinCb, Log2MinTb, Log2DiffMaxMinTb, MaxTransformDepthInter, MaxTransformDepthIntra;
    public bool SeparateColourPlane, ScalingListEnabled, Amp, Sao, Pcm, PcmLoopFilterDisabled, LongTermRefsPresent, TemporalMvp, StrongIntraSmoothing;
    public int PcmBitDepthLuma, PcmBitDepthChroma, Log2MinPcmCb, Log2DiffMaxMinPcmCb;
    public HevcScaling? Scaling;
    public HevcRps[] ShortTermSets = [];
    public int NumLongTermRefPicsSps;
    public int[] LtRefPicPocLsbSps = [];
    public bool[] UsedByCurrPicLtSps = [];

    public int CtbLog2 => Log2MinCb + Log2DiffMaxMinCb;

    public int PicSizeInCtbs => ((Width + (1 << CtbLog2) - 1) >> CtbLog2) * ((Height + (1 << CtbLog2) - 1) >> CtbLog2);

    public static HevcSps? Parse(ReadOnlySpan<byte> rbsp)
    {
        var r = new RbspReader(rbsp);
        r.Skip(16 + 4); // NAL header, sps_video_parameter_set_id
        var sps = new HevcSps { MaxSubLayers = (int)r.U(3) + 1 };
        _ = r.Flag(); // sps_temporal_id_nesting_flag
        r.Skip(3);
        sps.ProfileIdc = (int)r.U(5);
        r.Skip(32 + 4 + 43 + 1 + 8); // compatibility flags, source flags, reserved, general_level_idc
        Span<bool> profile = stackalloc bool[8];
        Span<bool> level = stackalloc bool[8];
        for (var i = 0; i < sps.MaxSubLayers - 1; i++)
            (profile[i], level[i]) = (r.Flag(), r.Flag());
        if (sps.MaxSubLayers > 1)
            r.Skip(2 * (9 - sps.MaxSubLayers));
        for (var i = 0; i < sps.MaxSubLayers - 1; i++)
            r.Skip((profile[i] ? 88 : 0) + (level[i] ? 8 : 0));
        sps.Id = (int)r.Ue();
        sps.ChromaFormatIdc = (int)r.Ue();
        if (sps.Id > 15 || sps.ChromaFormatIdc > 3)
            return null;
        if (sps.ChromaFormatIdc == 3)
            sps.SeparateColourPlane = r.Flag();
        sps.Width = (int)r.Ue();
        sps.Height = (int)r.Ue();
        if (r.Flag())
        {
            var (unitX, unitY) = sps.ChromaFormatIdc switch { 1 => (2, 2), 2 => (2, 1), _ => (1, 1) };
            sps.ConfLeft = (int)r.Ue() * unitX;
            sps.ConfRight = (int)r.Ue() * unitX;
            sps.ConfTop = (int)r.Ue() * unitY;
            sps.ConfBottom = (int)r.Ue() * unitY;
        }

        sps.BitDepthLuma = (int)r.Ue() + 8;
        sps.BitDepthChroma = (int)r.Ue() + 8;
        sps.Log2MaxPocLsb = (int)r.Ue() + 4;
        if (sps.Log2MaxPocLsb > 16)
            return null;
        var allLayers = r.Flag();
        for (var i = allLayers ? 0 : sps.MaxSubLayers - 1; i < sps.MaxSubLayers; i++)
        {
            // The highest sub-layer's values (the decoder decodes them all).
            sps.MaxDecPicBuffering = (int)r.Ue() + 1;
            sps.MaxNumReorder = (int)r.Ue();
            sps.MaxLatencyIncreasePlus1 = (int)r.Ue();
        }

        sps.Log2MinCb = (int)r.Ue() + 3;
        sps.Log2DiffMaxMinCb = (int)r.Ue();
        sps.Log2MinTb = (int)r.Ue() + 2;
        sps.Log2DiffMaxMinTb = (int)r.Ue();
        sps.MaxTransformDepthInter = (int)r.Ue();
        sps.MaxTransformDepthIntra = (int)r.Ue();
        sps.ScalingListEnabled = r.Flag();
        if (sps.ScalingListEnabled)
            sps.Scaling = r.Flag() ? HevcScaling.Parse(ref r) : HevcScaling.Defaults();
        if (sps.ScalingListEnabled && sps.Scaling is null)
            return null;
        sps.Amp = r.Flag();
        sps.Sao = r.Flag();
        sps.Pcm = r.Flag();
        if (sps.Pcm)
        {
            sps.PcmBitDepthLuma = (int)r.U(4) + 1;
            sps.PcmBitDepthChroma = (int)r.U(4) + 1;
            sps.Log2MinPcmCb = (int)r.Ue() + 3;
            sps.Log2DiffMaxMinPcmCb = (int)r.Ue();
            sps.PcmLoopFilterDisabled = r.Flag();
        }

        var sets = (int)r.Ue();
        if (sets > 64)
            return null;
        sps.ShortTermSets = new HevcRps[sets];
        for (var i = 0; i < sets; i++)
        {
            if (HevcRps.Parse(ref r, i, sets, sps.ShortTermSets, out _) is not { } set)
                return null;
            sps.ShortTermSets[i] = set;
        }

        sps.LongTermRefsPresent = r.Flag();
        if (sps.LongTermRefsPresent)
        {
            sps.NumLongTermRefPicsSps = (int)r.Ue();
            if (sps.NumLongTermRefPicsSps > 32)
                return null;
            sps.LtRefPicPocLsbSps = new int[sps.NumLongTermRefPicsSps];
            sps.UsedByCurrPicLtSps = new bool[sps.NumLongTermRefPicsSps];
            for (var i = 0; i < sps.NumLongTermRefPicsSps; i++)
                (sps.LtRefPicPocLsbSps[i], sps.UsedByCurrPicLtSps[i]) = ((int)r.U(sps.Log2MaxPocLsb), r.Flag());
        }

        sps.TemporalMvp = r.Flag();
        sps.StrongIntraSmoothing = r.Flag();
        return r.Failed || sps.Width <= 0 || sps.Height <= 0 || sps.Width > 16384 || sps.Height > 16384 ? null : sps;
    }
}

internal sealed class HevcPps
{
    public int Id, SpsId, NumExtraSliceHeaderBits, NumRefIdxL0Default, NumRefIdxL1Default, InitQpMinus26, DiffCuQpDeltaDepth;
    public int CbQpOffset, CrQpOffset, NumTileColumns = 1, NumTileRows = 1, BetaOffsetDiv2, TcOffsetDiv2, Log2ParallelMergeLevel;
    public bool DependentSliceSegments, OutputFlagPresent, SignDataHiding, CabacInitPresent, ConstrainedIntraPred, TransformSkip, CuQpDelta;
    public bool SliceChromaQpOffsetsPresent, WeightedPred, WeightedBipred, TransquantBypass, Tiles, EntropyCodingSync, UniformSpacing;
    public bool LoopFilterAcrossTiles, LoopFilterAcrossSlices, DeblockingOverrideEnabled, DeblockingDisabled, ListsModificationPresent;
    public bool SliceHeaderExtensionPresent;
    public readonly int[] ColumnWidthMinus1 = new int[19], RowHeightMinus1 = new int[21];
    public HevcScaling? Scaling;

    public static HevcPps? Parse(ReadOnlySpan<byte> rbsp)
    {
        var r = new RbspReader(rbsp);
        r.Skip(16);
        var pps = new HevcPps { Id = (int)r.Ue(), SpsId = (int)r.Ue() };
        if (pps.Id > 63 || pps.SpsId > 15)
            return null;
        pps.DependentSliceSegments = r.Flag();
        pps.OutputFlagPresent = r.Flag();
        pps.NumExtraSliceHeaderBits = (int)r.U(3);
        pps.SignDataHiding = r.Flag();
        pps.CabacInitPresent = r.Flag();
        pps.NumRefIdxL0Default = (int)r.Ue() + 1;
        pps.NumRefIdxL1Default = (int)r.Ue() + 1;
        pps.InitQpMinus26 = r.Se();
        pps.ConstrainedIntraPred = r.Flag();
        pps.TransformSkip = r.Flag();
        pps.CuQpDelta = r.Flag();
        if (pps.CuQpDelta)
            pps.DiffCuQpDeltaDepth = (int)r.Ue();
        pps.CbQpOffset = r.Se();
        pps.CrQpOffset = r.Se();
        pps.SliceChromaQpOffsetsPresent = r.Flag();
        pps.WeightedPred = r.Flag();
        pps.WeightedBipred = r.Flag();
        pps.TransquantBypass = r.Flag();
        pps.Tiles = r.Flag();
        pps.EntropyCodingSync = r.Flag();
        if (pps.Tiles)
        {
            pps.NumTileColumns = (int)r.Ue() + 1;
            pps.NumTileRows = (int)r.Ue() + 1;
            if (pps.NumTileColumns > 20 || pps.NumTileRows > 22)
                return null;
            pps.UniformSpacing = r.Flag();
            if (!pps.UniformSpacing)
            {
                for (var i = 0; i < pps.NumTileColumns - 1; i++)
                    pps.ColumnWidthMinus1[i] = (int)r.Ue();
                for (var i = 0; i < pps.NumTileRows - 1; i++)
                    pps.RowHeightMinus1[i] = (int)r.Ue();
            }

            pps.LoopFilterAcrossTiles = r.Flag();
        }

        pps.LoopFilterAcrossSlices = r.Flag();
        if (r.Flag())
        {
            pps.DeblockingOverrideEnabled = r.Flag();
            pps.DeblockingDisabled = r.Flag();
            if (!pps.DeblockingDisabled)
            {
                pps.BetaOffsetDiv2 = r.Se();
                pps.TcOffsetDiv2 = r.Se();
            }
        }

        if (r.Flag() && (pps.Scaling = HevcScaling.Parse(ref r)) is null)
            return null;
        pps.ListsModificationPresent = r.Flag();
        pps.Log2ParallelMergeLevel = (int)r.Ue() + 2;
        pps.SliceHeaderExtensionPresent = r.Flag();
        return r.Failed ? null : pps;
    }
}

/// <summary>What the decoder needs of an HEVC slice segment header (7.3.6.1): POC, reference picture sets and their bit counts.</summary>
internal sealed class HevcSlice
{
    public int NalType, TemporalId, PpsId, SliceType, PocLsb, StRpsBits, RefNumDeltaPocs, NumLongTermSps;
    public bool FirstSliceSegment, NoOutputOfPriorPics, Dependent, PicOutput = true, ShortTermRpsFromSps;
    public HevcRps? Rps;

    /// <summary>Long-term entries: POC (full when <c>Msb</c>, else its LSBs), used by the current picture.</summary>
    public readonly List<(int Poc, bool Msb, bool Used)> LongTerm = [];

    public bool IsIrap => NalType is >= 16 and <= 23;

    public bool IsIdr => NalType is 19 or 20;

    public bool IsRasl => NalType is 8 or 9;

    public bool IsIntra => SliceType == 2;

    /// <summary>
    /// Parses the header. Long-term entries are returned raw (poc_lsb_lt, delta_poc_msb_present_flag, used_by_curr_pic_lt_flag) with their
    /// accumulated DeltaPocMsbCycleLt in <see cref="LongTermCycles"/>: the decoder resolves them once the picture's POC is known.
    /// </summary>
    public static HevcSlice? Parse(ReadOnlySpan<byte> rbsp, HevcPps?[] ppss, HevcSps?[] spss)
    {
        var r = new RbspReader(rbsp);
        r.Skip(1);
        var slice = new HevcSlice { NalType = (int)r.U(6) };
        r.Skip(6);
        slice.TemporalId = (int)r.U(3) - 1;
        slice.FirstSliceSegment = r.Flag();
        if (slice.IsIrap)
            slice.NoOutputOfPriorPics = r.Flag();
        slice.PpsId = (int)r.Ue();
        if (slice.PpsId > 63 || ppss[slice.PpsId] is not { } pps || spss[pps.SpsId] is not { } sps)
            return null;
        if (!slice.FirstSliceSegment)
        {
            if (pps.DependentSliceSegments)
                slice.Dependent = r.Flag();
            r.Skip(RbspReader.CeilLog2(sps.PicSizeInCtbs));
        }

        if (slice.Dependent)
            return r.Failed ? null : slice;
        r.Skip(pps.NumExtraSliceHeaderBits);
        slice.SliceType = (int)r.Ue();
        if (pps.OutputFlagPresent)
            slice.PicOutput = r.Flag();
        if (sps.SeparateColourPlane)
            r.Skip(2);
        if (!slice.IsIdr)
        {
            slice.PocLsb = (int)r.U(sps.Log2MaxPocLsb);
            slice.ShortTermRpsFromSps = r.Flag();
            if (!slice.ShortTermRpsFromSps)
            {
                var before = r.Position;
                slice.Rps = HevcRps.Parse(ref r, sps.ShortTermSets.Length, sps.ShortTermSets.Length, sps.ShortTermSets, out slice.RefNumDeltaPocs);
                if (slice.Rps is null)
                    return null;
                slice.StRpsBits = r.Position - before;
            }
            else
            {
                var index = sps.ShortTermSets.Length > 1 ? (int)r.U(RbspReader.CeilLog2(sps.ShortTermSets.Length)) : 0;
                if (index >= sps.ShortTermSets.Length)
                    return null;
                slice.Rps = sps.ShortTermSets[index];
            }

            if (sps.LongTermRefsPresent)
            {
                slice.NumLongTermSps = sps.NumLongTermRefPicsSps > 0 ? (int)r.Ue() : 0;
                var pics = (int)r.Ue();
                if (slice.NumLongTermSps > sps.NumLongTermRefPicsSps || slice.NumLongTermSps + pics > 32)
                    return null;
                var cycle = 0;
                for (var i = 0; i < slice.NumLongTermSps + pics; i++)
                {
                    int lsb;
                    bool used;
                    if (i < slice.NumLongTermSps)
                    {
                        var at = sps.NumLongTermRefPicsSps > 1 ? (int)r.U(RbspReader.CeilLog2(sps.NumLongTermRefPicsSps)) : 0;
                        (lsb, used) = (sps.LtRefPicPocLsbSps[at], sps.UsedByCurrPicLtSps[at]);
                    }
                    else
                    {
                        (lsb, used) = ((int)r.U(sps.Log2MaxPocLsb), r.Flag());
                    }

                    var msb = r.Flag();
                    if (i == 0 || i == slice.NumLongTermSps)
                        cycle = 0;
                    if (msb)
                        cycle += (int)r.Ue();
                    slice.LongTerm.Add((lsb, msb, used));
                    slice.LongTermCycles.Add(cycle);
                }
            }
        }

        return r.Failed ? null : slice;
    }

    /// <summary>DeltaPocMsbCycleLt per long-term entry (7-52).</summary>
    public readonly List<int> LongTermCycles = [];
}
