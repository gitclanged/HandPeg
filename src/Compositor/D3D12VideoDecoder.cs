using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

/// <summary>The codecs the native D3D12 Video decoder parses (others fall back to FFmpeg or the CPU: MfVideoDecoder).</summary>
internal enum NativeCodec
{
    H264,
    Hevc,

    /// <summary>VP9 Profile 0 / 2 (Pass 6.0A5, A6: D3D12VideoDecoder.Vp9.cs).</summary>
    Vp9,
}

/// <summary>
/// A decoded picture leaving the decoder in presentation order: its DPB slot (released by <see cref="D3D12VideoDecoder.Release"/>), its
/// container time and duration (100 ns), whether it is a key frame (IDR / IRAP / all-intra), the VideoDecode fence value of its decode, and
/// (Pass 6.0.3) the output divisor it was decoded at (1 native; 2 or 4 a downscaled live tile, D3D12VideoDecoder.Downscale.cs).
/// </summary>
internal readonly record struct DecodedPicture(int Slot, long Time, long Duration, bool KeyFrame, ulong Decoded, int Divisor = 1)
{
    public bool IsValid => Decoded != 0;
}

/// <summary>
/// Native Direct3D 12 Video decoding (Pass 6.0A): an ID3D12VideoDecoder and its decoder heap on the compositor's device, recording
/// ID3D12VideoDecodeCommandLists for the device's VideoDecode queue (NORMAL priority), decoding H.264 (progressive 4:2:0 8-bit) and HEVC
/// (Main, Main 10) access units that Media Foundation demuxed into a texture-array DPB of NV12 / P010 slices (every decode tier takes
/// arrays). No D3D11 device, no ID3D10Multithread lock: the preview's Graphics queue never waits on a decode.
/// <para>The decoder keeps the reference state DXVA needs (H.264: POC types 0-2, sliding window and MMCO marking; HEVC: POC, the five
/// reference picture sets, RASL skipping after a CRA landing) and bumps pictures out in POC order once more than the stream's reorder
/// depth wait. <see cref="CopyToAsync"/> (B3, Pass 6.0A5) records a picture's copy into a frame-cache texture on the decoder's private copy
/// queue behind its decode (a GPU-side wait, no CPU wait) and returns the copy's fence value (the cached frame's ready fence); the next
/// decode waits for that copy on the GPU before it may overwrite the slot. Decoders alternate between the device's two decode queues.
/// Drivers needing reference-only allocations decode with DecodeFrame1, its conversion output writing the picture beside the DPB.</para>
/// <para>Threads: one decode lane at a time (MfVideoDecoder's owner). <see cref="Probe"/> is thread-safe.</para>
/// </summary>
internal sealed unsafe partial class D3D12VideoDecoder : IDisposable
{
    // Pass 6.0B2: the DecodeFrame1 command-allocator / bitstream ring, as deep as DecodeSubmissionRing.MaxDepth; _depth of it is used.
    private const int Allocators = DecodeSubmissionRing.MaxDepth;
    private const int MaxSlots = 18;

    // The ring depth for this adapter (DecodeSubmissionRing.Depth: AMD VCN its in-flight cap plus one on its one serialized queue, a
    // stepped-down adapter 1, others the full ring), set at each Configure so a sticky step-down takes effect on the next sequence.
    private int _depth = 3;

    private readonly Dx12Device _gpu;
    private readonly Dx12Queue _queue;
    private readonly NativeCodec _codec;
    private nint _video, _decoder, _heap, _dpb, _list;
    private readonly nint[] _allocators = new nint[Allocators];
    private readonly ulong[] _allocatorDone = new ulong[Allocators];
    private readonly nint[] _bitstreams = new nint[Allocators];
    private readonly byte*[] _bitstreamData = new byte*[Allocators];
    private readonly ulong[] _bitstreamSize = new ulong[Allocators];

    // Pass 6.0B3: which bitstreams are GPU_UPLOAD (ReBAR VRAM, within the device's budget), and the cached scratch a picture's bitstream is
    // assembled in (start codes, slices, zero tail) before one sequential copy into the mapped, write-combined buffer.
    private readonly bool[] _bitstreamGpu = new bool[Allocators];
    private byte[] _assembly = [];
    private int _current;
    private ulong _lastSubmitted;
    private uint _feedback;

    // B3 (Pass 6.0A5): the last picture copy out of the DPB (its copy queue's fence and value): decodes wait for it on the GPU, and the
    // CPU only before the DPB is released. Reference-only drivers: the conversion output array beside the DPB and the DecodeFrame1 list.
    private Dx12Fence? _copyFence;
    private ulong _copyValue;
    private nint _out, _list1;
    private int _outWidth, _outHeight;
    private VideoScaleSupport? _outScale;
    private uint _histogramComponents;

    // Active configuration (decoder, heap and DPB are remade when it changes, at a key frame).
    private int _codedWidth, _codedHeight, _slots;
    private bool _tenBit;
    private Guid _profile;

    private readonly H264Sps?[] _h264Sps = new H264Sps?[32];
    private readonly H264Pps?[] _h264Pps = new H264Pps?[256];
    private readonly HevcSps?[] _hevcSps = new HevcSps?[16];
    private readonly HevcPps?[] _hevcPps = new HevcPps?[64];

    private readonly Slot[] _dpbState = new Slot[MaxSlots];
    private readonly List<int> _pending = [];
    private readonly Queue<int> _ready = new();

    // The active sequence's visible picture (SetCrop).
    private (int Left, int Top, int Width, int Height) _crop;

    // A5 (Pass 6.0A4): an in-place HEVC reconfigure hands the old sequence's last pictures (drained into _ready) out after it, from the old
    // DPB with its crop and bit depth (slot + MaxSlots); the old DPB is released once the last of them is released, or on Flush / Dispose.
    private readonly Queue<DecodedPicture> _handoff = new();
    private nint _handoffDpb;
    private ulong _handoffDecoded;
    private int _handoffSlots, _handoffOut;
    private (int Left, int Top, int Width, int Height) _handoffCrop;
    private bool _handoffTenBit;
    private int _epoch, _reorder, _lastOutputEpoch = int.MinValue, _lastOutputPoc;
    private bool _afterFlush = true, _haveKey;
    private int _landingEpoch, _landingPoc;

    // H.264 picture order and frame numbering state (8.2.1).
    private int _prevPocMsb, _prevPocLsb, _prevFrameNumOffset, _prevFrameNum;
    private bool _prevHadMmco5;
    private int _maxLongTermFrameIdx = -1;

    // HEVC: prevTid0Pic's POC parts, and whether the current IRAP's RASL pictures are skipped.
    private int _prevTid0Lsb, _prevTid0Msb;
    private bool _skipRasl;

    private byte[] _rbsp = new byte[4096];
    private readonly List<(int Start, int Length)> _slices = [];

    private struct Slot
    {
        public bool Busy, ShortRef, LongRef, Output;
        public int FrameNum, LongTermFrameIdx, TopPoc, BottomPoc, Poc, Epoch;
        public long Time, Duration;
        public bool Key;
        public ulong Decoded;

        // F12: the last decode that wrote or read the slot (its decode-queue value), and the last copy out of it (the copy queue's fence and
        // value): a copy waits only for the decodes that touch its slot, a decode only for the copies out of the slots it touches.
        public ulong Touched, Copied;
        public Dx12Fence? CopyFence;

        // VP9: times the slot is out for copying (a show_existing_frame may show it again before it is released).
        public int Shows;

        public readonly bool Reference => ShortRef || LongRef;
    }

    private D3D12VideoDecoder(Dx12Device gpu, Dx12Queue queue, NativeCodec codec)
    {
        _gpu = gpu;
        _queue = queue;
        _codec = codec;
    }

    /// <summary>
    /// The visible picture's offset and size inside the coded (aligned) stream, and its bit depth: the active sequence's or (A5, Pass 6.0A4)
    /// the previous sequence's while one of its handed-off pictures is out (between <see cref="TryTake"/> and <see cref="Release"/>).
    /// </summary>
    public int CropLeft => _handoffOut > 0 ? _handoffCrop.Left : _crop.Left;

    public int CropTop => _handoffOut > 0 ? _handoffCrop.Top : _crop.Top;

    public int VisibleWidth => _handoffOut > 0 ? _handoffCrop.Width : _crop.Width;

    public int VisibleHeight => _handoffOut > 0 ? _handoffCrop.Height : _crop.Height;

    public bool TenBit => _handoffOut > 0 ? _handoffTenBit : _tenBit;

    public int PicturesDecoded { get; private set; }

    /// <summary>Why the native path cannot be used on this device at all (WARP, no video device), else null.</summary>
    public static string? Unavailable(Dx12Device? gpu) =>
        gpu is null ? "no Direct3D 12 device" : gpu.IsWarp ? "WARP has no video decoder" : !gpu.Capabilities.VideoDecode ? "no ID3D12VideoDevice" : null;

    /// <summary>
    /// Makes a decoder for <paramref name="codec"/> when the stream's parameter sets (<paramref name="sequenceHeader"/>: SPS / PPS / VPS in
    /// Annex B or avcC / hvcC form, may be empty) and the device allow it; null with <paramref name="why"/> otherwise (the caller falls back).
    /// </summary>
    public static D3D12VideoDecoder? TryCreate(Dx12Device gpu, NativeCodec codec, ReadOnlySpan<byte> sequenceHeader, out string why)
    {
        why = Unavailable(gpu) ?? "";
        SweepRetired();
        SweepRetiredUploads();
        if (why.Length > 0 || gpu.NextVideoDecode() is not { } queue)
            return null;
        var video = Com.Query(gpu.DevicePointer, Iid.D3D12VideoDevice);
        if (video == 0)
        {
            why = "no ID3D12VideoDevice";
            return null;
        }

        var decoder = new D3D12VideoDecoder(gpu, queue, codec) { _video = video };
        try
        {
            // VP9 has no sequence header: the device's Profile 0 support decides now, each key frame configures (D3D12VideoDecoder.Vp9.cs).
            if (codec == NativeCodec.Vp9)
            {
                // Pass 6.0A5 task 6: HANDPEG_NEXTGEN_OFF=vp9 forces the fallback (MfVideoDecoder) on capable hardware too.
                if (!NextGenGates.Allows(NextGenFeature.Vp9))
                {
                    why = "VP9 native decode turned off (HANDPEG_NEXTGEN_OFF)";
                    decoder.Dispose();
                    return null;
                }

                // F17: either profile admits the stream; its first key frame's own profile and size are checked exactly (Configure).
                if (Probe(video, D3D12Video.ProfileVp9, 1280, 720, false, out _, out _) || Probe(video, D3D12Video.ProfileVp9Profile2, 1280, 720, true, out _, out _))
                    return decoder;
                why = "no D3D12 video decode profile for VP9";
                decoder.Dispose();
                return null;
            }

            decoder.ParseParameterSets(ConfigBlob(sequenceHeader, codec));
            if (decoder.SequenceUnsupported() is { } unsupported)
            {
                why = unsupported;
                decoder.Dispose();
                return null;
            }

            if (decoder.FirstSequence() is { } check && decoder.Configure(check.Width, check.Height, check.TenBit, check.Profile, check.Slots, out why) is false)
            {
                decoder.Dispose();
                return null;
            }

            return decoder;
        }
        catch (GpuException ex) when (!ex.IsDeviceLost)
        {
            AppLog.Write("The D3D12 Video decoder is unavailable", ex);
            why = ex.Message;
            decoder.Dispose();
            return null;
        }
    }

    /// <summary>True when the device decodes <paramref name="profile"/> at this size and format (D3D12_FEATURE_VIDEO_DECODE_SUPPORT).</summary>
    public static bool Probe(nint video, in Guid profile, int width, int height, bool tenBit, out uint configurationFlags, out uint tier)
    {
        var support = new FeatureDataVideoDecodeSupport
        {
            Configuration = new VideoDecodeConfiguration { DecodeProfile = profile },
            Width = (uint)width,
            Height = (uint)height,
            DecodeFormat = tenBit ? Dxgi12Format.P010 : Dxgi12Format.Nv12,
            FrameRateNumerator = 30,
            FrameRateDenominator = 1,
        };
        var ok = D3D12Video.CheckDecodeSupport(video, ref support) && (support.SupportFlags & D3D12Video.DecodeSupported) != 0;
        (configurationFlags, tier) = (support.ConfigurationFlags, support.DecodeTier);
        return ok && tier >= 1;
    }

    // MF_MT_MPEG_SEQUENCE_HEADER is Annex B for MF's sources; an avcC / hvcC record is converted to Annex B parameter sets.
    private static byte[] ConfigBlob(ReadOnlySpan<byte> header, NativeCodec codec)
    {
        if (header.Length < 7 || NalUnits.IsAnnexB(header))
            return header.ToArray();
        var output = new List<byte>();
        if (codec == NativeCodec.H264 && header[0] == 1)
        {
            // avcC: version, profile, compat, level, lengthSizeMinusOne, numSps (5 bits), {size, sps}..., numPps, {size, pps}...
            var at = 5;
            for (var kind = 0; kind < 2 && at < header.Length; kind++)
            {
                var count = kind == 0 ? header[at++] & 31 : header[at++];
                for (var i = 0; i < count && at + 2 <= header.Length; i++)
                {
                    var size = (header[at] << 8) | header[at + 1];
                    at += 2;
                    if (at + size > header.Length)
                        break;
                    output.AddRange([0, 0, 0, 1]);
                    output.AddRange(header.Slice(at, size).ToArray());
                    at += size;
                }
            }
        }
        else if (codec == NativeCodec.Hevc && header[0] == 1 && header.Length > 23)
        {
            // hvcC: 22 header bytes, numOfArrays, {type, numNalus (2), {size (2), nal}...}...
            var at = 23;
            for (int arrays = header[22], a = 0; a < arrays && at + 3 <= header.Length; a++)
            {
                var count = (header[at + 1] << 8) | header[at + 2];
                at += 3;
                for (var i = 0; i < count && at + 2 <= header.Length; i++)
                {
                    var size = (header[at] << 8) | header[at + 1];
                    at += 2;
                    if (at + size > header.Length)
                        break;
                    output.AddRange([0, 0, 0, 1]);
                    output.AddRange(header.Slice(at, size).ToArray());
                    at += size;
                }
            }
        }

        return [.. output];
    }

    private ReadOnlySpan<byte> Rbsp(ReadOnlySpan<byte> nal, int limit = int.MaxValue)
    {
        var length = Math.Min(nal.Length, limit);
        if (_rbsp.Length < length)
            _rbsp = new byte[Math.Max(length, _rbsp.Length * 2)];
        return _rbsp.AsSpan(0, NalUnits.Unescape(nal[..length], _rbsp));
    }

    private void ParseParameterSets(ReadOnlySpan<byte> data)
    {
        var annexB = NalUnits.IsAnnexB(data);
        var at = 0;
        while (NalUnits.Next(data, annexB, ref at, out var start, out var length))
            ParameterSet(data.Slice(start, length));
    }

    // Stores an SPS / PPS NAL unit; true when the NAL unit was one.
    private bool ParameterSet(ReadOnlySpan<byte> nal)
    {
        if (nal.Length < 2)
            return false;
        if (_codec == NativeCodec.H264)
        {
            switch (nal[0] & 31)
            {
                case 7 when H264Sps.Parse(Rbsp(nal)) is { } sps:
                    _h264Sps[sps.Id] = sps;
                    return true;
                case 8 when H264Pps.Parse(Rbsp(nal), _h264Sps) is { } pps:
                    _h264Pps[pps.Id] = pps;
                    return true;
                case 7 or 8:
                    return true;
                default:
                    return false;
            }
        }

        switch ((nal[0] >> 1) & 63)
        {
            case 33 when HevcSps.Parse(Rbsp(nal)) is { } sps:
                _hevcSps[sps.Id] = sps;
                return true;
            case 34 when HevcPps.Parse(Rbsp(nal)) is { } pps:
                _hevcPps[pps.Id] = pps;
                return true;
            case 32 or 33 or 34:
                return true;
            default:
                return false;
        }
    }

    // Why the stream's first parameter sets cannot be decoded natively; null when they can (or none was given yet).
    private string? SequenceUnsupported()
    {
        if (_codec == NativeCodec.H264)
            return _h264Sps.FirstOrDefault(s => s is not null) is { } sps ? H264Unsupported(sps, _h264Pps.FirstOrDefault(p => p?.SpsId == sps.Id)) : null;
        return _hevcSps.FirstOrDefault(s => s is not null) is { } hevc ? HevcUnsupported(hevc) : null;
    }

    private (int Width, int Height, bool TenBit, Guid Profile, int Slots)? FirstSequence()
    {
        if (_codec == NativeCodec.H264)
            return _h264Sps.FirstOrDefault(s => s is not null) is { } sps ? Sequence(sps) : null;
        return _hevcSps.FirstOrDefault(s => s is not null) is { } hevc ? Sequence(hevc) : null;
    }

    private static (int, int, bool, Guid, int) Sequence(H264Sps sps) =>
        (sps.CodedWidth, sps.CodedHeight, false, D3D12Video.ProfileH264, Math.Min(H264DpbFrames(sps) + 2, MaxSlots));

    private static (int, int, bool, Guid, int) Sequence(HevcSps sps) =>
        (sps.Width, sps.Height, sps.BitDepthLuma > 8, sps.BitDepthLuma > 8 ? D3D12Video.ProfileHevcMain10 : D3D12Video.ProfileHevcMain,
            Math.Min(sps.MaxDecPicBuffering + 2, MaxSlots));

    private static string? H264Unsupported(H264Sps sps, H264Pps? pps) =>
        sps.ChromaFormatIdc != 1 ? "H.264 other than 4:2:0"
        : sps.BitDepthLuma != 8 || sps.BitDepthChroma != 8 ? "10-bit H.264"
        : !sps.FrameMbsOnly ? "interlaced H.264"
        : pps is { NumSliceGroups: > 1 } ? "H.264 slice groups (FMO)"
        : null;

    private static string? HevcUnsupported(HevcSps sps) =>
        sps.ChromaFormatIdc != 1 ? "HEVC other than 4:2:0"
        : sps.BitDepthLuma > 10 || sps.BitDepthChroma != sps.BitDepthLuma ? "HEVC beyond Main 10"
        : null;

    // Table A-1 MaxDpbMbs: the DPB frames a level allows at this size (when the VUI does not say).
    private static int H264DpbFrames(H264Sps sps)
    {
        if (sps.MaxDecFrameBuffering >= 0)
            return Math.Clamp(Math.Max(sps.MaxDecFrameBuffering, sps.MaxNumRefFrames), 1, 16);
        var mbs = sps.LevelIdc switch
        {
            9 or 10 => 396, 11 => sps.Constraint3 ? 396 : 900, 12 or 13 or 20 => 2376, 21 => 4752, 22 or 30 => 8100, 31 => 18000, 32 => 20480,
            40 or 41 => 32768, 42 => 34816, 50 => 110400, 51 or 52 => 184320, _ => 696320,
        };
        var frames = mbs / Math.Max(sps.WidthInMbs * sps.HeightInMapUnits * (sps.FrameMbsOnly ? 1 : 2), 1);
        return Math.Clamp(Math.Max(frames, sps.MaxNumRefFrames), 1, 16);
    }

    // (Re)makes decoder, heap and DPB for a sequence; false (with why) when the device cannot decode it.
    private bool Configure(int width, int height, bool tenBit, Guid profile, int slots, out string why)
    {
        why = "";
        if (_decoder != 0 && width == _codedWidth && height == _codedHeight && tenBit == _tenBit && profile == _profile && slots <= _slots)
            return true;
        if (!Probe(_video, profile, width, height, tenBit, out var flags, out _))
        {
            var name = profile == D3D12Video.ProfileH264 ? "H.264" : _codec == NativeCodec.Vp9 ? tenBit ? "VP9 Profile 2" : "VP9" : tenBit ? "HEVC Main 10" : "HEVC Main";
            why = $"no D3D12 video decode profile for {name} at {width}x{height}";
            return false;
        }

        WaitIdle();
        ReleaseDecoder();
        var referenceOnly = (flags & D3D12Video.ConfigReferenceOnlyAllocations) != 0;
        var alignedWidth = (width + 15) & ~15;
        var alignedHeight = (flags & D3D12Video.ConfigHeightAlignment32) != 0 ? (height + 31) & ~31 : (height + 15) & ~15;
        var format = tenBit ? Dxgi12Format.P010 : Dxgi12Format.Nv12;
        var configuration = new VideoDecodeConfiguration { DecodeProfile = profile };
        Com.Check(D3D12Video.CreateDecoder(_video, new VideoDecoderDesc { Configuration = configuration }, out _decoder), "ID3D12VideoDevice::CreateVideoDecoder");
        var heapDesc = new VideoDecoderHeapDesc
        {
            Configuration = configuration,
            DecodeWidth = (uint)alignedWidth,
            DecodeHeight = (uint)alignedHeight,
            Format = format,
            FrameRateNumerator = 30,
            FrameRateDenominator = 1,
            MaxDecodePictureBufferCount = (uint)slots,
        };
        Com.Check(D3D12Video.CreateDecoderHeap(_video, heapDesc, out _heap), "ID3D12VideoDevice::CreateVideoDecoderHeap");
        var desc = D3D12.Texture2D(alignedWidth, alignedHeight, format, referenceOnly ? D3D12Video.ResourceFlagReferenceOnly : D3D12.ResourceFlagNone, 1, (ushort)slots);
        Com.Check(_gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeDefault), D3D12.HeapFlagNone, desc, D3D12.StateCommon, null, out _dpb), "CreateCommittedResource (video DPB)");
        D3D12.Name(_dpb, "HandPeg D3D12 video DPB");
        _gpu.CountTexture();
        // Pass 6.0B2: a deeper ring records the next picture while earlier ones decode (no per-frame CPU wait on the allocator); the
        // VideoDecode queue and its in-flight cap stay VideoDecodePolicy's (AMD VCN: one queue, two in flight, Dx12Queue.SubmitDecode).
        _depth = Math.Clamp(DecodeSubmissionRing.Depth(_gpu.VendorId, _gpu.DeviceId, _gpu.AdapterLuid), 1, Allocators);
        if (_list == 0)
        {
            for (var i = 0; i < Allocators; i++)
                Com.Check(_gpu.Device.CreateCommandAllocator(D3D12.CommandListVideoDecode, out _allocators[i]), "CreateCommandAllocator (video decode)");
            Com.Check(_gpu.Device.CreateCommandList(D3D12.CommandListVideoDecode, _allocators[0], 0, Iid.D3D12VideoDecodeCommandList, out _list), "CreateCommandList (video decode)");
            Com.Check(D3D12Video.Close(_list), "ID3D12VideoDecodeCommandList::Close");
            D3D12.Name(_list, "HandPeg video decode");
        }

        // B3 / A6 (Pass 6.0A5): a driver needing reference-only allocations (no copy or shader may read its DPB) decodes with DecodeFrame1,
        // its conversion output (same size, format and colour space) writing each picture into a plain array beside the DPB.
        if (referenceOnly)
        {
            if (_list1 == 0)
                _list1 = Com.Query(_list, D3D12Video.IidDecodeCommandList1);
            if (_list1 == 0)
            {
                ReleaseDecoder();
                why = "reference-only allocations without ID3D12VideoDecodeCommandList1";
                return false;
            }

            // W1 F5: the conversion DecodeFrame1 asks (same size, format and colour space) is checked first, with the output scale range
            // and decode histograms the device offers (filmstrip / 1:1 DIP downscale and scopes ask CanOutput / HistogramComponents).
            if (!ProbeConversion(_video, profile, alignedWidth, alignedHeight, format, out var scale))
            {
                ReleaseDecoder();
                why = "reference-only allocations without a supported decode output conversion";
                return false;
            }

            (_outScale, _histogramComponents) = (scale, ProbeHistogram(_video, profile, alignedWidth, alignedHeight, format));

            var output = D3D12.Texture2D(alignedWidth, alignedHeight, format, D3D12.ResourceFlagNone, 1, (ushort)slots);
            Com.Check(_gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeDefault), D3D12.HeapFlagNone, output, D3D12.StateCommon, null, out _out),
                "CreateCommittedResource (video decode output)");
            D3D12.Name(_out, "HandPeg D3D12 video decode output");
            _gpu.CountTexture();
            (_outWidth, _outHeight) = (alignedWidth, alignedHeight);
        }

        (_codedWidth, _codedHeight, _tenBit, _profile, _slots) = (width, height, tenBit, profile, slots);
        NoteDecodeSize(alignedWidth, alignedHeight, format, flags);
        Array.Clear(_dpbState);
        _pending.Clear();
        _ready.Clear();
        return true;
    }

    /// <summary>
    /// True when DecodeFrame1's conversion output can be <paramref name="width"/> x <paramref name="height"/> for the current sequence
    /// (reference-only decoders only: D3D12_FEATURE_VIDEO_DECODE_CONVERSION_SUPPORT's scale range and flags; W1 F5).
    /// </summary>
    public bool CanOutput(int width, int height) => _out != 0 && _outScale is { } scale && D3D12Video.ScaleAllows(scale, _outWidth, _outHeight, width, height);

    /// <summary>
    /// Pass 6.0B2 Scrub Turbo: the DecodeFrame1 output divisor for a layer drawn in a <paramref name="boxWidth"/> x <paramref name="boxHeight"/>
    /// box: DecodeDownscale's choice (only while scrubbing, never for exact frames) where this sequence's conversion output can make that even
    /// size (CanOutput: the device's scale range and flags; AMD VCN often has no decode-time scaler), else the next smaller divisor, else 1.
    /// </summary>
    public int ScrubDivisor(bool scrubbing, bool exactFrames, double boxWidth, double boxHeight)
    {
        for (var divisor = DecodeDownscale.Divisor(scrubbing, exactFrames, boxWidth, boxHeight, _codedWidth, _codedHeight); divisor > 1; divisor /= 2)
        {
            var (width, height) = DecodeDownscale.Output(_outWidth, _outHeight, divisor);
            if (CanOutput(width, height))
                return divisor;
        }

        return 1;
    }

    /// <summary>D3D12_VIDEO_DECODE_HISTOGRAM_COMPONENT_FLAGS DecodeFrame1 can fill for the current sequence (0: none; the scopes compute their own).</summary>
    public uint HistogramComponents => _out != 0 ? _histogramComponents : 0;

    // D3D12_FEATURE_VIDEO_DECODE_CONVERSION_SUPPORT for a conversion that only moves the picture (W1 F5).
    private static bool ProbeConversion(nint video, in Guid profile, int width, int height, uint format, out VideoScaleSupport? scale)
    {
        var support = new FeatureDataVideoDecodeConversionSupport
        {
            Configuration = new VideoDecodeConfiguration { DecodeProfile = profile },
            DecodeWidth = (uint)width,
            DecodeHeight = (uint)height,
            DecodeFormat = format,
            DecodeColorSpace = D3D12Video.ColorSpaceStudio709,
            OutputFormat = format,
            OutputColorSpace = D3D12Video.ColorSpaceStudio709,
            FrameRateNumerator = 30,
            FrameRateDenominator = 1,
        };
        var ok = D3D12Video.CheckConversionSupport(video, ref support) && (support.SupportFlags & D3D12Video.ConversionSupported) != 0;
        scale = ok ? support.ScaleSupport : null;
        return ok;
    }

    // D3D12_FEATURE_VIDEO_DECODE_HISTOGRAM: the components DecodeFrame1 can count (0 where the runtime or device has none).
    private static uint ProbeHistogram(nint video, in Guid profile, int width, int height, uint format)
    {
        var support = new FeatureDataVideoDecodeHistogram { DecodeProfile = profile, Width = (uint)width, Height = (uint)height, DecodeFormat = format };
        return D3D12Video.CheckHistogramSupport(video, ref support) && support.BinCount > 0 ? support.Components : 0;
    }

    /// <summary>
    /// DPB subresources of slot <paramref name="slot"/>: its luma and chroma planes (plane slice 1 follows every array slice); a handed-off
    /// picture's (slot + MaxSlots, A5) in the previous sequence's DPB; a downscaled picture's (Pass 6.0.3) in its divisor's array.
    /// </summary>
    public (nint Resource, uint Luma, uint Chroma) Planes(int slot, int divisor = 1) => divisor > 1 ? ScaledPlanes(slot, divisor) : slot >= MaxSlots
        ? (_handoffDpb, (uint)(slot - MaxSlots), (uint)(slot - MaxSlots + _handoffSlots))
        : (_out != 0 ? _out : _dpb, (uint)slot, (uint)(slot + _slots));

    // ----- Access units -----

    /// <summary>
    /// Decodes one demuxed access unit (Annex B or 4-byte length-prefixed NAL units) with its container time and duration (100 ns): new
    /// parameter sets are stored, the picture's slices are decoded on the VideoDecode queue, and pictures whose turn has come move to
    /// the output queue (<see cref="TryTake"/>). Throws <see cref="GpuException"/> when the stream turns into something this decoder
    /// does not decode (the caller reopens it another way).
    /// </summary>
    public void Decode(ReadOnlySpan<byte> accessUnit, long time, long duration, long skipNonRefBeforeTicks = long.MinValue)
    {
        _skipBeforeTicks = skipNonRefBeforeTicks;
        if (_codec == NativeCodec.Vp9)
        {
            DecodeVp9(accessUnit, time, duration);
            return;
        }

        var annexB = NalUnits.IsAnnexB(accessUnit);
        var at = 0;
        _slices.Clear();
        var firstSlice = -1;
        while (NalUnits.Next(accessUnit, annexB, ref at, out var start, out var length))
        {
            var nal = accessUnit.Slice(start, length);
            if (ParameterSet(nal))
                continue;
            if (_codec == NativeCodec.H264)
            {
                var type = nal[0] & 31;
                if (type is 1 or 5)
                    _slices.Add((start, length));
                else if (type is 10 or 11)
                    _afterFlushPoc = true; // end of sequence: the next picture starts POC afresh
                else if (type is 2 or 3 or 4)
                    throw new GpuException(Com.Unsupported, "H.264 data partitioning");
            }
            else
            {
                var type = (nal[0] >> 1) & 63;
                var layer = ((nal[0] & 1) << 5) | (nal[1] >> 3);
                if (layer != 0)
                    continue;
                if (type is <= 9 or (>= 16 and <= 21))
                {
                    if (firstSlice < 0 || (nal.Length > 2 && (nal[2] & 0x80) != 0 && _slices.Count > 0))
                    {
                        // A new picture inside one sample (rare): decode what was gathered first.
                        if (_slices.Count > 0)
                        {
                            DecodePicture(accessUnit, time, duration);
                            _slices.Clear();
                        }

                        firstSlice = _slices.Count;
                    }

                    _slices.Add((start, length));
                }
                else if (type is 36 or 37)
                {
                    _noRaslNext = true;
                }
            }
        }

        if (_slices.Count > 0)
            DecodePicture(accessUnit, time, duration);
    }

    private bool _afterFlushPoc = true, _noRaslNext = true;

    private void DecodePicture(ReadOnlySpan<byte> unit, long time, long duration)
    {
        if (_codec == NativeCodec.H264)
            DecodeH264(unit, time, duration);
        else
            DecodeHevc(unit, time, duration);
    }

    /// <summary>The next picture in presentation order, if one is due; the caller copies or drops it, then calls <see cref="Release"/>.</summary>
    public bool TryTake(out DecodedPicture picture)
    {
        // A5: the previous sequence's handed-off pictures come first (they precede the new sequence in presentation order).
        if (_handoff.TryDequeue(out picture))
        {
            _handoffOut++;
            return true;
        }

        if (_shown.TryDequeue(out picture))
            return true;

        picture = default;
        if (!_ready.TryDequeue(out var slot))
            return false;
        ref var s = ref _dpbState[slot];
        picture = new DecodedPicture(slot, s.Time, s.Duration, s.Key, s.Decoded, _slotDivisor[slot]);
        return true;
    }

    /// <summary>Ends the picture's output: its slot is free again once no later picture references it.</summary>
    public void Release(in DecodedPicture picture)
    {
        if (picture.Slot is >= MaxSlots and < 2 * MaxSlots)
        {
            // A5: a handed-off picture; the old DPB goes with the last of them.
            if (_handoffOut > 0 && --_handoffOut == 0 && _handoff.Count == 0)
                ReleaseHandoff();
            return;
        }

        if ((uint)picture.Slot >= MaxSlots)
            return;
        ref var s = ref _dpbState[picture.Slot];
        if (s.Shows > 1)
        {
            s.Shows--; // VP9: shown again (show_existing_frame) and still out
            return;
        }

        (s.Shows, s.Output) = (0, false);
        if (!s.Reference)
            s.Busy = false;
    }

    /// <summary>End of stream: every waiting picture becomes due, in order.</summary>
    public void Drain()
    {
        while (Bump())
        {
        }
    }

    /// <summary>
    /// Seek: forgets every picture and all reference state (the next access unit is a key frame; pictures leading it in presentation
    /// order are not output, RASL pictures of a CRA are not decoded).
    /// </summary>
    public void Flush()
    {
        WaitIdle();
        Array.Clear(_dpbState);
        _pending.Clear();
        _ready.Clear();
        _handoff.Clear();
        if (_handoffOut == 0)
            ReleaseHandoff();
        (_afterFlush, _afterFlushPoc, _noRaslNext, _haveKey) = (true, true, true, false);
        _lastOutputEpoch = int.MinValue;
        _maxLongTermFrameIdx = -1;
        _epoch++;
        ResetCatchUp();
        ResetVp9();
    }

    /// <summary>
    /// Copies <paramref name="picture"/>'s visible planes (<paramref name="width"/> x <paramref name="height"/>) into <paramref name="target"/>
    /// and returns once the copy is done (a texture read without a ready fence: the held picture).
    /// </summary>
    public void CopyTo(in DecodedPicture picture, Dx12Texture target, FrameUploader uploader, int width, int height) =>
        uploader.WaitFor(CopyToAsync(picture, target, uploader, width, height), "Waiting for a decoded picture copy");

    /// <summary>
    /// B3 (Pass 6.0A5): records the copy of <paramref name="picture"/>'s visible planes into <paramref name="target"/> (an NV12 / P010
    /// frame-cache texture) and returns the copy queue's fence value without waiting. The copy queue waits on the GPU for the decodes that
    /// touched its slot (the picture's own and any later one reading or rewriting it: no DPB subresource is used by both queues at once), and a
    /// decode touching the slot waits on the GPU for this copy (F12: per slot); the CPU waits for neither. Callers pass the native visible
    /// size: a downscaled picture (Pass 6.0.3) copies its divided crop and size (CopyRegion).
    /// </summary>
    public ulong CopyToAsync(in DecodedPicture picture, Dx12Texture target, FrameUploader uploader, int width, int height)
    {
        var (resource, luma, chroma) = Planes(picture.Slot, picture.Divisor);
        var (left, top, copyWidth, copyHeight) = CopyRegion(picture.Slot, picture.Divisor, width, height);
        if (picture.Slot is >= MaxSlots and < 2 * MaxSlots)
        {
            // A5: a handed-off picture from the previous sequence's detached DPB (_handoffDpb) never indexes _dpbState.
            var handoffAfter = picture.Decoded == 0 ? _handoffDecoded : picture.Decoded;
            var handoffValue = uploader.CopyPlanesAfter(resource, luma, chroma, target, left, top, copyWidth, copyHeight, _queue.Fence, handoffAfter);
            (_copyFence, _copyValue) = (uploader.Fence, handoffValue);
            return handoffValue;
        }

        // F12: after the picture's own decode and any later decode that read or rewrote its slot (never beside one that touches it); decodes
        // of other slots run on while it copies.
        ref var s = ref _dpbState[picture.Slot];
        var after = Math.Max(picture.Decoded, s.Touched);
        var value = uploader.CopyPlanesAfter(resource, luma, chroma, target, left, top, copyWidth, copyHeight, _queue.Fence, after == 0 ? _lastSubmitted : after);
        (_copyFence, _copyValue) = (uploader.Fence, value);
        (s.CopyFence, s.Copied) = (uploader.Fence, value);
        return value;
    }

    // Every decode, then every picture copy out of the DPB, done (bounded): before the DPB, an allocator or the decoder goes.
    private void WaitIdle()
    {
        if (_lastSubmitted != 0 && !_queue.IsDone(_lastSubmitted) && !_queue.Fence.Wait(_lastSubmitted, 5000))
            Dx12Queue.TimedOut(_gpu, "Waiting for a D3D12 video decode");
        if (_copyFence is { } copies && copies.Completed < _copyValue && !copies.Wait(_copyValue, 5000))
            Dx12Queue.TimedOut(_gpu, "Waiting for a decoded picture copy");
    }

    // Moves the earliest waiting picture (epoch, then POC) to the output queue; false when none waits.
    private bool Bump()
    {
        if (_pending.Count == 0)
            return false;
        var best = 0;
        for (var i = 1; i < _pending.Count; i++)
        {
            ref var a = ref _dpbState[_pending[i]];
            ref var b = ref _dpbState[_pending[best]];
            if (a.Epoch < b.Epoch || a.Epoch == b.Epoch && a.Poc < b.Poc)
                best = i;
        }

        var slot = _pending[best];
        _pending.RemoveAt(best);
        ref var s = ref _dpbState[slot];
        (_lastOutputEpoch, _lastOutputPoc) = (s.Epoch, s.Poc);
        _ready.Enqueue(slot);
        return true;
    }

    // Adds the decoded picture to the waiting list and bumps what is due; a picture arriving behind one already output deepens the reorder.
    // A seek-landing key frame (immediate) has minimum output POC in its epoch (earlier leading pictures are discarded), so it outputs in 1 decode.
    private void Queue(int slot, bool immediate = false)
    {
        ref var s = ref _dpbState[slot];
        if (!s.Output)
            return;
        if (immediate && _pending.Count == 0)
        {
            (_lastOutputEpoch, _lastOutputPoc) = (s.Epoch, s.Poc);
            _ready.Enqueue(slot);
            return;
        }
        if (s.Epoch == _lastOutputEpoch && s.Poc < _lastOutputPoc)
        {
            _reorder = Math.Min(_reorder + 1, 16);
            _ready.Enqueue(slot);
            return;
        }

        _pending.Add(slot);
        while (_pending.Count > _reorder)
            Bump();
    }

    // A free DPB slot, bumping waiting pictures when every slot is taken; throws when references fill the DPB.
    private int FreeSlot()
    {
        for (var attempt = 0; attempt <= MaxSlots; attempt++)
        {
            for (var i = 0; i < _slots; i++)
            {
                if (!_dpbState[i].Busy)
                    return i;
            }

            if (!Bump())
                break;

            // A bumped picture frees its slot only once released (copied or dropped): the caller drains the output queue between
            // pictures, so a full DPB of waiting pictures is a stream needing more slots than it declared.
            foreach (var ready in _ready)
            {
                ref var s = ref _dpbState[ready];
                if (!s.Reference && !s.Output)
                    s.Busy = false;
            }
        }

        throw new GpuException(Com.Unsupported, "The stream needs more decoded pictures than its DPB declares");
    }

    // ----- H.264 -----

    private void DecodeH264(ReadOnlySpan<byte> unit, long time, long duration)
    {
        var (start, length) = _slices[0];
        if (H264Slice.Parse(Rbsp(unit.Slice(start, length), 4096), _h264Pps, _h264Sps) is not { } slice)
            throw new GpuException(Com.Unsupported, "An H.264 slice header could not be read");
        var pps = _h264Pps[slice.PpsId]!;
        var sps = _h264Sps[pps.SpsId]!;
        if ((H264Unsupported(sps, pps) ?? (slice.FieldPic ? "interlaced H.264" : null)) is { } reason)
            throw new GpuException(Com.Unsupported, reason);
        if (slice.RedundantPicCnt > 0)
            return;

        var key = slice.IsIdr || AllIntraH264(unit);
        if (_afterFlush)
        {
            if (!key)
                return; // nothing to predict from until a key frame
            if (!Configure(sps.CodedWidth, sps.CodedHeight, false, D3D12Video.ProfileH264, Math.Min(H264DpbFrames(sps) + 2, MaxSlots), out var why))
                throw new GpuException(Com.Unsupported, why);
            SetCrop(sps.CropLeft, sps.CropTop, sps.CodedWidth - sps.CropLeft - sps.CropRight, sps.CodedHeight - sps.CropTop - sps.CropBottom);
            _reorder = sps.MaxNumReorderFrames >= 0 ? sps.MaxNumReorderFrames
                : sps.ProfileIdc == 66 || sps.Constraint3 && sps.ProfileIdc is 44 or 100 or 110 or 122 or 244 ? 0 : Math.Clamp(sps.MaxNumRefFrames, 1, 4);
        }
        else if (slice.IsIdr && (sps.CodedWidth != _codedWidth || sps.CodedHeight != _codedHeight || Math.Min(H264DpbFrames(sps) + 2, MaxSlots) > _slots))
        {
            Drain();
            throw new GpuException(Com.Unsupported, "The H.264 stream changed size mid-stream");
        }

        // Picture order count (8.2.1).
        if (slice.IsIdr || _afterFlushPoc)
        {
            if (slice.IsIdr || _afterFlush)
                _epoch++;
            (_prevPocMsb, _prevPocLsb, _prevFrameNumOffset, _prevFrameNum, _prevHadMmco5) = (0, slice.IsIdr ? 0 : slice.PocLsb, 0, slice.FrameNum, false);
            _afterFlushPoc = false;
        }

        int top, bottom, frameNumOffset = 0;
        if (sps.PocType == 0)
        {
            var maxLsb = 1 << sps.Log2MaxPocLsb;
            var (prevMsb, prevLsb) = slice.IsIdr ? (0, 0) : (_prevPocMsb, _prevPocLsb);
            var msb = slice.PocLsb < prevLsb && prevLsb - slice.PocLsb >= maxLsb / 2 ? prevMsb + maxLsb
                : slice.PocLsb > prevLsb && slice.PocLsb - prevLsb > maxLsb / 2 ? prevMsb - maxLsb : prevMsb;
            top = msb + slice.PocLsb;
            bottom = top + slice.DeltaPocBottom;
            if (slice.NalRefIdc != 0)
                (_prevPocMsb, _prevPocLsb) = (msb, slice.PocLsb);
        }
        else
        {
            frameNumOffset = slice.IsIdr ? 0 : _prevFrameNum > slice.FrameNum ? _prevFrameNumOffset + sps.MaxFrameNum : _prevFrameNumOffset;
            if (sps.PocType == 1)
            {
                var cycle = sps.OffsetForRefFrame.Length;
                var abs = cycle != 0 ? frameNumOffset + slice.FrameNum : 0;
                if (slice.NalRefIdc == 0 && abs > 0)
                    abs--;
                var expected = 0;
                if (abs > 0)
                {
                    var delta = 0;
                    foreach (var offset in sps.OffsetForRefFrame)
                        delta += offset;
                    expected = (abs - 1) / cycle * delta;
                    for (var i = 0; i <= (abs - 1) % cycle; i++)
                        expected += sps.OffsetForRefFrame[i];
                }

                if (slice.NalRefIdc == 0)
                    expected += sps.OffsetForNonRefPic;
                top = expected + slice.DeltaPoc0;
                bottom = top + sps.OffsetForTopToBottomField + slice.DeltaPoc1;
            }
            else
            {
                top = bottom = slice.IsIdr ? 0 : 2 * (frameNumOffset + slice.FrameNum) - (slice.NalRefIdc == 0 ? 1 : 0);
            }
        }

        var poc = Math.Min(top, bottom);
        var wasAfterFlush = _afterFlush;
        if (wasAfterFlush)
        {
            (_afterFlush, _haveKey, _landingEpoch, _landingPoc, _landingTime) = (false, true, _epoch, poc, time);
        }
        else if (_epoch == _landingEpoch && poc < _landingPoc)
        {
            // A leading picture of an open GOP after a seek: it references pictures before the landing, so it is neither decoded nor shown.
            AdvanceFrameNum(slice, frameNumOffset);
            return;
        }
        else if (CanSkipH264(slice.NalRefIdc, key, wasAfterFlush, time, _landingTime, _skipBeforeTicks))
        {
            AdvanceFrameNum(slice, frameNumOffset);
            NoteSkippedPicture(time);
            return;
        }

        var slot = FreeSlot();
        var pp = new DxvaPicParamsH264
        {
            FrameWidthInMbsMinus1 = (ushort)(sps.WidthInMbs - 1),
            FrameHeightInMbsMinus1 = (ushort)(sps.HeightInMapUnits - 1),
            CurrPic = (byte)slot,
            NumRefFrames = (byte)sps.MaxNumRefFrames,
            BitFields = (ushort)((1 << 4) // chroma_format_idc 1
                | ((slice.NalRefIdc != 0 ? 1 : 0) << 6) | ((pps.ConstrainedIntraPred ? 1 : 0) << 7) | ((pps.WeightedPred ? 1 : 0) << 8)
                | (pps.WeightedBipredIdc << 9) | (1 << 11) | (1 << 12) | ((pps.Transform8x8Mode ? 1 : 0) << 13)
                | ((sps.LevelIdc >= 31 ? 1 : 0) << 14) | ((AllIntraH264(unit) ? 1 : 0) << 15)),
            Reserved16Bits = 3,
            StatusReportFeedbackNumber = ++_feedback,
            PicInitQsMinus26 = (sbyte)(pps.PicInitQs - 26),
            ChromaQpIndexOffset = (sbyte)pps.ChromaQpIndexOffset,
            SecondChromaQpIndexOffset = (sbyte)pps.SecondChromaQpIndexOffset,
            ContinuationFlag = 1,
            PicInitQpMinus26 = (sbyte)(pps.PicInitQp - 26),
            NumRefIdxL0ActiveMinus1 = (byte)(pps.NumRefIdxL0Default - 1),
            NumRefIdxL1ActiveMinus1 = (byte)(pps.NumRefIdxL1Default - 1),
            FrameNum = (ushort)slice.FrameNum,
            Log2MaxFrameNumMinus4 = (byte)(sps.Log2MaxFrameNum - 4),
            PicOrderCntType = (byte)sps.PocType,
            Log2MaxPicOrderCntLsbMinus4 = (byte)(sps.PocType == 0 ? sps.Log2MaxPocLsb - 4 : 0),
            DeltaPicOrderAlwaysZeroFlag = (byte)(sps.PocType == 1 && sps.DeltaPicOrderAlwaysZero ? 1 : 0),
            Direct8x8InferenceFlag = (byte)(sps.Direct8x8Inference ? 1 : 0),
            EntropyCodingModeFlag = (byte)(pps.EntropyCoding ? 1 : 0),
            PicOrderPresentFlag = (byte)(pps.BottomFieldPicOrderPresent ? 1 : 0),
            DeblockingFilterControlPresentFlag = (byte)(pps.DeblockingFilterControlPresent ? 1 : 0),
            RedundantPicCntPresentFlag = (byte)(pps.RedundantPicCntPresent ? 1 : 0),
        };
        pp.CurrFieldOrderCnt[0] = top;
        pp.CurrFieldOrderCnt[1] = bottom;

        // RefFrameList: short-term references (most recent first), then long-term ones.
        Span<int> refs = stackalloc int[16];
        var count = 0;
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 0; i < _slots && count < 16; i++)
            {
                ref var r = ref _dpbState[i];
                if (pass == 0 ? r.ShortRef : r.LongRef)
                    refs[count++] = i;
            }
        }

        for (var i = 0; i < 16; i++)
        {
            if (i >= count)
            {
                pp.RefFrameList[i] = 0xFF;
                continue;
            }

            ref var r = ref _dpbState[refs[i]];
            pp.RefFrameList[i] = (byte)(refs[i] | (r.LongRef ? 0x80 : 0));
            pp.FieldOrderCntList[2 * i] = r.TopPoc;
            pp.FieldOrderCntList[2 * i + 1] = r.BottomPoc;
            pp.FrameNumList[i] = (ushort)(r.LongRef ? r.LongTermFrameIdx : r.FrameNum);
            pp.UsedForReferenceFlags |= 3u << (2 * i);
        }

        var qm = default(DxvaQmatrixH264);
        for (var i = 0; i < 6; i++)
        {
            for (var j = 0; j < 16; j++)
                qm.ScalingLists4x4[i * 16 + j] = pps.Scaling[i][j];
        }

        for (var j = 0; j < 64; j++)
        {
            qm.ScalingLists8x8[j] = pps.Scaling[6][j];
            qm.ScalingLists8x8[64 + j] = pps.Scaling[7][j];
        }

        Submit(unit, slot, &pp, (uint)sizeof(DxvaPicParamsH264), &qm, (uint)sizeof(DxvaQmatrixH264));
        ref var current = ref _dpbState[slot];
        current = new Slot
        {
            Busy = true,
            Output = true,
            FrameNum = slice.FrameNum,
            TopPoc = top,
            BottomPoc = bottom,
            Poc = poc,
            Epoch = _epoch,
            Time = time,
            Duration = duration,
            Key = key,
            Decoded = _lastSubmitted,
            Touched = _lastSubmitted,
        };

        if (slice.NalRefIdc != 0)
            MarkH264(sps, slice, slot);
        if (slice.HasMmco5)
        {
            // Memory reset: the picture's POC becomes relative to itself and later pictures form a new output epoch after it.
            var temp = Math.Min(current.TopPoc, current.BottomPoc);
            (current.TopPoc, current.BottomPoc, current.Poc) = (current.TopPoc - temp, current.BottomPoc - temp, 0);
            (_prevPocMsb, _prevPocLsb) = (0, current.TopPoc);
            Drain();
            current.Epoch = ++_epoch;
        }

        AdvanceFrameNum(slice, frameNumOffset);
        Queue(slot, immediate: wasAfterFlush);
    }

    private void AdvanceFrameNum(H264Slice slice, int frameNumOffset)
    {
        var mmco5 = slice.HasMmco5;
        (_prevFrameNumOffset, _prevFrameNum, _prevHadMmco5) = (mmco5 ? 0 : frameNumOffset, mmco5 ? 0 : slice.FrameNum, mmco5);
    }

    private bool AllIntraH264(ReadOnlySpan<byte> unit)
    {
        foreach (var (start, length) in _slices)
        {
            var nal = unit.Slice(start, Math.Min(length, 16));
            var r = new RbspReader(Rbsp(nal, 16));
            r.Skip(8);
            _ = r.Ue();
            if (r.Ue() % 5 is not (2 or 4))
                return false;
        }

        return true;
    }

    // Decoded reference picture marking (8.2.5) for the picture just decoded into slot.
    private void MarkH264(H264Sps sps, H264Slice slice, int slot)
    {
        ref var current = ref _dpbState[slot];
        if (slice.IsIdr)
        {
            for (var i = 0; i < _slots; i++)
            {
                if (i != slot)
                    Unref(i);
            }

            if (slice.LongTermReference)
                (current.LongRef, current.LongTermFrameIdx, _maxLongTermFrameIdx) = (true, 0, 0);
            else
                (current.ShortRef, _maxLongTermFrameIdx) = (true, -1);
            return;
        }

        var currPicNum = slice.FrameNum;
        int Wrap(in Slot s) => s.FrameNum > currPicNum ? s.FrameNum - sps.MaxFrameNum : s.FrameNum;
        var madeLong = false;
        if (slice.AdaptiveMarking)
        {
            foreach (var (op, a, b) in slice.Mmco)
            {
                switch (op)
                {
                    case 1:
                        for (var i = 0; i < _slots; i++)
                        {
                            if (i != slot && _dpbState[i].ShortRef && Wrap(_dpbState[i]) == currPicNum - (a + 1))
                                Unref(i);
                        }

                        break;
                    case 2:
                        for (var i = 0; i < _slots; i++)
                        {
                            if (_dpbState[i].LongRef && _dpbState[i].LongTermFrameIdx == a)
                                Unref(i);
                        }

                        break;
                    case 3:
                        for (var i = 0; i < _slots; i++)
                        {
                            if (_dpbState[i].LongRef && _dpbState[i].LongTermFrameIdx == b)
                                Unref(i);
                        }

                        for (var i = 0; i < _slots; i++)
                        {
                            if (i != slot && _dpbState[i].ShortRef && Wrap(_dpbState[i]) == currPicNum - (a + 1))
                                (_dpbState[i].ShortRef, _dpbState[i].LongRef, _dpbState[i].LongTermFrameIdx) = (false, true, b);
                        }

                        break;
                    case 4:
                        _maxLongTermFrameIdx = b - 1;
                        for (var i = 0; i < _slots; i++)
                        {
                            if (_dpbState[i].LongRef && _dpbState[i].LongTermFrameIdx > _maxLongTermFrameIdx)
                                Unref(i);
                        }

                        break;
                    case 5:
                        for (var i = 0; i < _slots; i++)
                        {
                            if (i != slot)
                                Unref(i);
                        }

                        _maxLongTermFrameIdx = -1;
                        break;
                    case 6:
                        for (var i = 0; i < _slots; i++)
                        {
                            if (i != slot && _dpbState[i].LongRef && _dpbState[i].LongTermFrameIdx == b)
                                Unref(i);
                        }

                        (current.LongRef, current.LongTermFrameIdx, madeLong) = (true, b, true);
                        break;
                }
            }
        }
        else
        {
            // Sliding window: the oldest short-term reference goes once the DPB holds max_num_ref_frames.
            var shortCount = 0;
            var longCount = 0;
            var oldest = -1;
            for (var i = 0; i < _slots; i++)
            {
                if (i == slot)
                    continue;
                if (_dpbState[i].LongRef)
                    longCount++;
                if (!_dpbState[i].ShortRef)
                    continue;
                shortCount++;
                if (oldest < 0 || Wrap(_dpbState[i]) < Wrap(_dpbState[oldest]))
                    oldest = i;
            }

            if (shortCount + longCount >= Math.Max(sps.MaxNumRefFrames, 1) && oldest >= 0)
                Unref(oldest);
        }

        if (!madeLong)
            current.ShortRef = true;
    }

    private void Unref(int slot)
    {
        ref var s = ref _dpbState[slot];
        (s.ShortRef, s.LongRef) = (false, false);
        if (!s.Output && !_ready.Contains(slot))
            s.Busy = false;
    }

    // ----- HEVC -----

    private void DecodeHevc(ReadOnlySpan<byte> unit, long time, long duration)
    {
        var (start, length) = _slices[0];
        if (HevcSlice.Parse(Rbsp(unit.Slice(start, length), 4096), _hevcPps, _hevcSps) is not { FirstSliceSegment: true } slice)
            throw new GpuException(Com.Unsupported, "An HEVC slice segment header could not be read");
        var pps = _hevcPps[slice.PpsId]!;
        var sps = _hevcSps[pps.SpsId]!;
        if (HevcUnsupported(sps) is { } reason)
            throw new GpuException(Com.Unsupported, reason);

        var noRasl = false;
        if (slice.IsIrap)
        {
            noRasl = slice.IsIdr || slice.NalType is >= 16 and <= 18 || _noRaslNext;
            _skipRasl = noRasl;
            _noRaslNext = false;
            // A5 (Pass 6.0A4): an IDR of a new sequence remakes decoder, heap and DPB on any change Configure keys on (size, bit depth,
            // profile, DPB slots), not only the size: a Main to Main10 switch at the same size never keeps the 8-bit decoder and heap.
            var (width, height, tenBit, profile, slots) = Sequence(sps);
            var changed = sps.Width != _codedWidth || sps.Height != _codedHeight || tenBit != _tenBit || profile != _profile || slots > _slots;
            if (_afterFlush || noRasl && slice.IsIdr && changed)
            {
                if (!_afterFlush)
                {
                    // The old sequence's last pictures are handed out after the reconfigure instead of dropped by it.
                    Drain();
                    HandOff();
                }

                if (!Configure(width, height, tenBit, profile, slots, out var why))
                    throw new GpuException(Com.Unsupported, why);
                SetCrop(sps.ConfLeft, sps.ConfTop, sps.Width - sps.ConfLeft - sps.ConfRight, sps.Height - sps.ConfTop - sps.ConfBottom);
                _reorder = sps.MaxNumReorder;
            }
        }
        else if (_afterFlush || slice.IsRasl && _skipRasl)
        {
            return; // nothing decodable before the first IRAP, and a landing CRA's RASL pictures reference what came before it
        }

        // Picture order count (8.3.1).
        var maxLsb = 1 << sps.Log2MaxPocLsb;
        int msb;
        if (slice.IsIrap && noRasl)
        {
            msb = 0;
        }
        else
        {
            msb = slice.PocLsb < _prevTid0Lsb && _prevTid0Lsb - slice.PocLsb >= maxLsb / 2 ? _prevTid0Msb + maxLsb
                : slice.PocLsb > _prevTid0Lsb && slice.PocLsb - _prevTid0Lsb > maxLsb / 2 ? _prevTid0Msb - maxLsb : _prevTid0Msb;
        }

        var poc = msb + slice.PocLsb;
        var subLayerNonReference = slice.NalType <= 14 && slice.NalType % 2 == 0;
        if (slice.TemporalId == 0 && !subLayerNonReference && slice.NalType is not (6 or 7 or 8 or 9))
            (_prevTid0Lsb, _prevTid0Msb) = (slice.PocLsb, msb);

        if (slice.IsIrap && noRasl)
        {
            Drain();
            _epoch++;
            for (var i = 0; i < _slots; i++)
                Unref(i);
        }

        var wasAfterFlush = _afterFlush;
        if (wasAfterFlush)
        {
            (_afterFlush, _haveKey, _landingEpoch, _landingPoc, _landingTime) = (false, true, _epoch, poc, time);
        }

        // Reference picture sets (8.3.2): what the picture and later ones may use; everything else stops being a reference.
        Span<int> before = stackalloc int[16], after = stackalloc int[16], longCurr = stackalloc int[32];
        int nBefore = 0, nAfter = 0, nLong = 0;
        Span<bool> keep = stackalloc bool[MaxSlots];
        if (!slice.IsIdr && slice.Rps is { } rps)
        {
            for (var i = 0; i < slice.LongTerm.Count; i++)
            {
                var (lsb, hasMsb, used) = slice.LongTerm[i];
                var full = hasMsb ? poc - slice.LongTermCycles[i] * maxLsb - slice.PocLsb + lsb : lsb;
                var found = FindHevc(full, hasMsb ? -1 : maxLsb - 1, longTerm: null);
                if (found < 0)
                    continue;
                keep[found] = true;
                (_dpbState[found].ShortRef, _dpbState[found].LongRef) = (false, true);
                if (used && nLong < longCurr.Length)
                    longCurr[nLong++] = found;
            }

            for (var i = 0; i < rps.NumNegative; i++)
            {
                var found = FindHevc(poc + rps.Delta0[i], -1, longTerm: false);
                if (found < 0)
                    continue;
                keep[found] = true;
                if (rps.Used0[i])
                    before[nBefore++] = found;
            }

            for (var i = 0; i < rps.NumPositive; i++)
            {
                var found = FindHevc(poc + rps.Delta1[i], -1, longTerm: false);
                if (found < 0)
                    continue;
                keep[found] = true;
                if (rps.Used1[i])
                    after[nAfter++] = found;
            }
        }

        for (var i = 0; i < _slots; i++)
        {
            if (!keep[i] && _dpbState[i].Reference)
                Unref(i);
        }

        if (CanSkipHevc(slice.NalType, slice.TemporalId, sps.MaxSubLayers, slice.IsIrap, wasAfterFlush, time, _landingTime, _skipBeforeTicks))
        {
            NoteSkippedPicture(time);
            return;
        }

        // Leading pictures (RADL) of the landing IRAP precede it in presentation order: decoded (others may reference them), not shown.
        var output = slice.PicOutput && !(_epoch == _landingEpoch && poc < _landingPoc);
        var slot = FreeSlot();
        var pp = new DxvaPicParamsHevc
        {
            PicWidthInMinCbsY = (ushort)(sps.Width >> sps.Log2MinCb),
            PicHeightInMinCbsY = (ushort)(sps.Height >> sps.Log2MinCb),
            FormatAndSequenceInfoFlags = (ushort)(sps.ChromaFormatIdc | (sps.SeparateColourPlane ? 1 << 2 : 0) | ((sps.BitDepthLuma - 8) << 3)
                | ((sps.BitDepthChroma - 8) << 6) | ((sps.Log2MaxPocLsb - 4) << 9)),
            CurrPic = (byte)slot,
            SpsMaxDecPicBufferingMinus1 = (byte)(sps.MaxDecPicBuffering - 1),
            Log2MinLumaCodingBlockSizeMinus3 = (byte)(sps.Log2MinCb - 3),
            Log2DiffMaxMinLumaCodingBlockSize = (byte)sps.Log2DiffMaxMinCb,
            Log2MinTransformBlockSizeMinus2 = (byte)(sps.Log2MinTb - 2),
            Log2DiffMaxMinTransformBlockSize = (byte)sps.Log2DiffMaxMinTb,
            MaxTransformHierarchyDepthInter = (byte)sps.MaxTransformDepthInter,
            MaxTransformHierarchyDepthIntra = (byte)sps.MaxTransformDepthIntra,
            NumShortTermRefPicSets = (byte)sps.ShortTermSets.Length,
            NumLongTermRefPicsSps = (byte)sps.NumLongTermRefPicsSps,
            NumRefIdxL0DefaultActiveMinus1 = (byte)(pps.NumRefIdxL0Default - 1),
            NumRefIdxL1DefaultActiveMinus1 = (byte)(pps.NumRefIdxL1Default - 1),
            InitQpMinus26 = (sbyte)pps.InitQpMinus26,
            NumDeltaPocsOfRefRpsIdx = (byte)(slice.ShortTermRpsFromSps ? 0 : slice.RefNumDeltaPocs),
            NumBitsForShortTermRpsInSlice = (ushort)(slice.ShortTermRpsFromSps ? 0 : slice.StRpsBits),
            CodingParamToolFlags = (sps.ScalingListEnabled ? 1u : 0) | (sps.Amp ? 1u << 1 : 0) | (sps.Sao ? 1u << 2 : 0) | (sps.Pcm ? 1u << 3 : 0)
                | (sps.Pcm ? (uint)(sps.PcmBitDepthLuma - 1) << 4 | (uint)(sps.PcmBitDepthChroma - 1) << 8
                    | (uint)(sps.Log2MinPcmCb - 3) << 12 | (uint)sps.Log2DiffMaxMinPcmCb << 14 : 0)
                | (sps.PcmLoopFilterDisabled ? 1u << 16 : 0) | (sps.LongTermRefsPresent ? 1u << 17 : 0) | (sps.TemporalMvp ? 1u << 18 : 0)
                | (sps.StrongIntraSmoothing ? 1u << 19 : 0) | (pps.DependentSliceSegments ? 1u << 20 : 0) | (pps.OutputFlagPresent ? 1u << 21 : 0)
                | (uint)pps.NumExtraSliceHeaderBits << 22 | (pps.SignDataHiding ? 1u << 25 : 0) | (pps.CabacInitPresent ? 1u << 26 : 0),
            CodingSettingPicturePropertyFlags = (pps.ConstrainedIntraPred ? 1u : 0) | (pps.TransformSkip ? 1u << 1 : 0) | (pps.CuQpDelta ? 1u << 2 : 0)
                | (pps.SliceChromaQpOffsetsPresent ? 1u << 3 : 0) | (pps.WeightedPred ? 1u << 4 : 0) | (pps.WeightedBipred ? 1u << 5 : 0)
                | (pps.TransquantBypass ? 1u << 6 : 0) | (pps.Tiles ? 1u << 7 : 0) | (pps.EntropyCodingSync ? 1u << 8 : 0)
                | (pps.UniformSpacing ? 1u << 9 : 0) | (pps.Tiles && pps.LoopFilterAcrossTiles ? 1u << 10 : 0)
                | (pps.LoopFilterAcrossSlices ? 1u << 11 : 0) | (pps.DeblockingOverrideEnabled ? 1u << 12 : 0)
                | (pps.DeblockingDisabled ? 1u << 13 : 0) | (pps.ListsModificationPresent ? 1u << 14 : 0)
                | (pps.SliceHeaderExtensionPresent ? 1u << 15 : 0) | (slice.IsIrap ? 1u << 16 : 0) | (slice.IsIdr ? 1u << 17 : 0)
                | (slice.IsIrap ? 1u << 18 : 0),
            PpsCbQpOffset = (sbyte)pps.CbQpOffset,
            PpsCrQpOffset = (sbyte)pps.CrQpOffset,
            DiffCuQpDeltaDepth = (byte)pps.DiffCuQpDeltaDepth,
            PpsBetaOffsetDiv2 = (sbyte)pps.BetaOffsetDiv2,
            PpsTcOffsetDiv2 = (sbyte)pps.TcOffsetDiv2,
            Log2ParallelMergeLevelMinus2 = (byte)(pps.Log2ParallelMergeLevel - 2),
            CurrPicOrderCntVal = poc,
            StatusReportFeedbackNumber = ++_feedback,
        };
        if (pps.Tiles)
        {
            pp.NumTileColumnsMinus1 = (byte)(pps.NumTileColumns - 1);
            pp.NumTileRowsMinus1 = (byte)(pps.NumTileRows - 1);
            if (!pps.UniformSpacing)
            {
                for (var i = 0; i < pps.NumTileColumns - 1; i++)
                    pp.ColumnWidthMinus1[i] = (ushort)pps.ColumnWidthMinus1[i];
                for (var i = 0; i < pps.NumTileRows - 1; i++)
                    pp.RowHeightMinus1[i] = (ushort)pps.RowHeightMinus1[i];
            }
        }

        // RefPicList: every reference picture in the DPB; the three current sets index into it.
        Span<int> listed = stackalloc int[15];
        var count = 0;
        for (var i = 0; i < _slots && count < 15; i++)
        {
            if (i != slot && _dpbState[i].Reference)
                listed[count++] = i;
        }

        for (var i = 0; i < 15; i++)
        {
            pp.RefPicList[i] = i < count ? (byte)(listed[i] | (_dpbState[listed[i]].LongRef ? 0x80 : 0)) : (byte)0xFF;
            pp.PicOrderCntValList[i] = i < count ? _dpbState[listed[i]].Poc : 0;
        }

        for (var i = 0; i < 8; i++)
        {
            pp.RefPicSetStCurrBefore[i] = i < nBefore ? IndexIn(listed[..count], before[i]) : (byte)0xFF;
            pp.RefPicSetStCurrAfter[i] = i < nAfter ? IndexIn(listed[..count], after[i]) : (byte)0xFF;
            pp.RefPicSetLtCurr[i] = i < nLong ? IndexIn(listed[..count], longCurr[i]) : (byte)0xFF;
        }

        var scaling = pps.Scaling ?? sps.Scaling;
        if (sps.ScalingListEnabled && scaling is not null)
        {
            var qm = default(DxvaQmatrixHevc);
            for (var m = 0; m < 6; m++)
            {
                for (var j = 0; j < 16; j++)
                    qm.ScalingLists0[m * 16 + j] = scaling.Lists[0][m][j];
                for (var j = 0; j < 64; j++)
                {
                    qm.ScalingLists1[m * 64 + j] = scaling.Lists[1][m][j];
                    qm.ScalingLists2[m * 64 + j] = scaling.Lists[2][m][j];
                }

                qm.DcCoefSizeId2[m] = scaling.Dc[0][m];
            }

            for (var j = 0; j < 64; j++)
            {
                qm.ScalingLists3[j] = scaling.Lists[3][0][j];
                qm.ScalingLists3[64 + j] = scaling.Lists[3][3][j];
            }

            (qm.DcCoefSizeId3[0], qm.DcCoefSizeId3[1]) = (scaling.Dc[1][0], scaling.Dc[1][3]);
            Submit(unit, slot, &pp, (uint)sizeof(DxvaPicParamsHevc), &qm, (uint)sizeof(DxvaQmatrixHevc));
        }
        else
        {
            Submit(unit, slot, &pp, (uint)sizeof(DxvaPicParamsHevc), null, 0);
        }

        _dpbState[slot] = new Slot
        {
            Busy = true,
            ShortRef = true,
            Output = output,
            Poc = poc,
            Epoch = _epoch,
            Time = time,
            Duration = duration,
            Key = slice.IsIrap,
            Decoded = _lastSubmitted,
            Touched = _lastSubmitted,
        };
        Queue(slot, immediate: wasAfterFlush);
    }

    private static byte IndexIn(ReadOnlySpan<int> listed, int slot)
    {
        var at = listed.IndexOf(slot);
        return at < 0 ? (byte)0xFF : (byte)at;
    }

    // The reference slot with this POC (mask -1: the full POC; else its low bits): long-term null any, false short-term only.
    private int FindHevc(int poc, int mask, bool? longTerm)
    {
        for (var i = 0; i < _slots; i++)
        {
            ref var s = ref _dpbState[i];
            if (!s.Reference || longTerm == false && !s.ShortRef)
                continue;
            if ((mask < 0 ? s.Poc : s.Poc & mask) == poc)
                return i;
        }

        return -1;
    }

    private void SetCrop(int left, int top, int width, int height) =>
        _crop = (left & ~1, top & ~1, Math.Max(width, 2) & ~1, Math.Max(height, 2) & ~1);

    // A5 (Pass 6.0A4): moves the drained pictures of the sequence being replaced, and its DPB, to the handoff before Configure remakes them.
    private void HandOff()
    {
        if (_ready.Count == 0 || _dpb == 0)
            return;
        ReleaseHandoff(); // an earlier handoff nobody took (two sequence changes back to back) goes first
        while (_ready.TryDequeue(out var slot))
        {
            ref var s = ref _dpbState[slot];
            _handoff.Enqueue(new DecodedPicture(slot + MaxSlots, s.Time, s.Duration, s.Key, s.Decoded, _slotDivisor[slot]));
        }

        // The handoff owns the arrays its pictures are copied from (the DPB, or a reference-only DPB's output array, and Pass 6.0.3 the
        // downscaled pictures' arrays): ReleaseDecoder leaves them.
        (_handoffDpb, _handoffDecoded, _handoffSlots, _handoffCrop, _handoffTenBit) = (_out != 0 ? _out : _dpb, _lastSubmitted, _slots, _crop, _tenBit);
        if (_out != 0)
            _out = 0;
        else
            _dpb = 0;
        HandOffScaled();
    }

    private void ReleaseHandoff()
    {
        _handoff.Clear();
        _handoffOut = 0;
        if (_handoffDpb == 0)
            return;
        if (_handoffDecoded != 0 && !_queue.IsDone(_handoffDecoded) && !_queue.Fence.Wait(_handoffDecoded, 5000))
            Dx12Queue.TimedOut(_gpu, "Waiting for a handed-off decode");
        if (_copyFence is { } copies && copies.Completed < _copyValue && !copies.Wait(_copyValue, 5000))
            Dx12Queue.TimedOut(_gpu, "Waiting for a handed-off picture copy"); // B3: its last copy may still read it
        _handoffDecoded = 0;
        Com.Release(ref _handoffDpb);
        ReleaseHandoffScaled();
    }

    // ----- Submission -----

    // Writes the picture's slices (start code + NAL unit each, padded to 128 bytes) into the allocator's bitstream buffer, then records
    // and submits DecodeFrame with the DPB's barriers on the VideoDecode queue.
    private void Submit(ReadOnlySpan<byte> unit, int slot, void* pictureParameters, uint pictureSize, void* matrix, uint matrixSize)
    {
        // Pass 6.0.3: the conversion output the picture writes (_out; a downscaled live tile its divisor's array), made before any recording.
        var (conversion, conversionWidth, conversionHeight) = ConversionOutput(slot);

        // The oldest allocator of the ring: waited for (CPU) only when the GPU is still on the picture _depth submissions back.
        _current = (_current + 1) % _depth;
        if (_allocatorDone[_current] != 0 && !_queue.Fence.Wait(_allocatorDone[_current], 5000))
            Dx12Queue.TimedOut(_gpu, "Waiting for a video decode allocator");

        // H.264 / HEVC slices go as start code + NAL unit; a VP9 frame goes as it is (DXVA_Slice_VPx_Short has the same layout).
        var prefix = _codec == NativeCodec.Vp9 ? 0 : 3;
        var bytes = 0;
        foreach (var (_, length) in _slices)
            bytes += length + prefix;
        var size = (ulong)((bytes + 127) & ~127);
        EnsureBitstream(size);
        var data = _bitstreamData[_current];
        var controls = new DxvaSliceShort[_slices.Count];
        if (_assembly.Length < (int)size)
            _assembly = new byte[Math.Max((int)size, _assembly.Length * 2)];
        var scratch = _assembly.AsSpan(0, (int)size);
        var at = 0;
        for (var i = 0; i < _slices.Count; i++)
        {
            var (start, length) = _slices[i];
            controls[i] = new DxvaSliceShort { BSNALunitDataLocation = (uint)at, SliceBytesInBuffer = (uint)(length + prefix) };
            if (prefix == 3)
            {
                scratch[at] = 0;
                scratch[at + 1] = 0;
                scratch[at + 2] = 1;
            }

            unit.Slice(start, length).CopyTo(scratch[(at + prefix)..]);
            at += length + prefix;
        }

        scratch[at..].Clear();
        scratch.CopyTo(new Span<byte>(data, (int)size));
        controls[^1].SliceBytesInBuffer += (uint)((int)size - at);

        var allocator = _allocators[_current];
        Com.Check(((delegate* unmanaged<nint, int>)Com.Table(allocator)[ID3D12CommandAllocatorSlot.Reset])(allocator), "ID3D12CommandAllocator::Reset (video)");
        Com.Check(D3D12Video.Reset(_list, allocator), "ID3D12VideoDecodeCommandList::Reset");

        // Barriers: the output slice to decode-write, referenced slices to decode-read (both planes), and back to COMMON after; with a
        // reference-only DPB or a downscaled picture also the conversion output's slice.
        var barriers = stackalloc ResourceBarrier[2 * MaxSlots + 2];
        var n = 0;
        for (var i = 0; i < _slots; i++)
        {
            var state = i == slot ? D3D12.StateVideoDecodeWrite : _dpbState[i].Reference ? D3D12.StateVideoDecodeRead : 0u;
            if (state == 0)
                continue;
            barriers[n++] = ResourceBarrier.Transition(_dpb, D3D12.StateCommon, state, (uint)i);
            barriers[n++] = ResourceBarrier.Transition(_dpb, D3D12.StateCommon, state, (uint)(i + _slots));
        }

        if (conversion != 0)
        {
            barriers[n++] = ResourceBarrier.Transition(conversion, D3D12.StateCommon, D3D12.StateVideoDecodeWrite, (uint)slot);
            barriers[n++] = ResourceBarrier.Transition(conversion, D3D12.StateCommon, D3D12.StateVideoDecodeWrite, (uint)(slot + _slots));
        }

        D3D12Video.ResourceBarrier(_list, (uint)n, barriers);
        var textures = stackalloc nint[MaxSlots];
        var subresources = stackalloc uint[MaxSlots];
        for (var i = 0; i < _slots; i++)
            (textures[i], subresources[i]) = (_dpb, (uint)i);

        fixed (DxvaSliceShort* slices = controls)
        {
            var input = new VideoDecodeInputStreamArguments
            {
                NumFrameArguments = matrix != null ? 3u : 2u,
                Argument0 = new VideoDecodeFrameArgument { Type = D3D12Video.ArgumentPictureParameters, Size = pictureSize, Data = pictureParameters },
                NumTexture2Ds = (uint)_slots,
                Texture2Ds = textures,
                Subresources = subresources,
                Bitstream = _bitstreams[_current],
                BitstreamSize = size,
                Heap = _heap,
            };
            var sliceArgument = new VideoDecodeFrameArgument { Type = D3D12Video.ArgumentSliceControl, Size = (uint)(sizeof(DxvaSliceShort) * controls.Length), Data = slices };
            if (matrix != null)
            {
                input.Argument1 = new VideoDecodeFrameArgument { Type = D3D12Video.ArgumentInverseQuantizationMatrix, Size = matrixSize, Data = matrix };
                input.Argument2 = sliceArgument;
            }
            else
            {
                input.Argument1 = sliceArgument;
            }

            if (conversion != 0)
            {
                // DecodeFrame1: the reference picture into the DPB, the output picture (same size, format and colour space) into _out, or
                // (Pass 6.0.3) scaled into its divisor's array.
                var output1 = new VideoDecodeOutputStreamArguments1
                {
                    OutputTexture2D = conversion,
                    OutputSubresource = (uint)slot,
                    ConversionEnable = 1,
                    ConversionReference = _dpb,
                    ConversionReferenceSubresource = (uint)slot,
                    OutputColorSpace = D3D12Video.ColorSpaceStudio709,
                    DecodeColorSpace = D3D12Video.ColorSpaceStudio709,
                    OutputWidth = (uint)conversionWidth,
                    OutputHeight = (uint)conversionHeight,
                };
                var crumb = GpuNativeBreadcrumbs.EnterHot(NativeCallNames.DecodeFrame1);
                D3D12Video.DecodeFrame1(_list1, _decoder, &output1, &input);
                crumb.Leave();
            }
            else
            {
                var output = new VideoDecodeOutputStreamArguments { OutputTexture2D = _dpb, OutputSubresource = (uint)slot };
                var crumb = GpuNativeBreadcrumbs.EnterHot("D3D12Video.DecodeFrame");
                D3D12Video.DecodeFrame(_list, _decoder, &output, &input);
                crumb.Leave();
            }
        }

        for (var i = 0; i < n; i++)
            (barriers[i].StateBefore, barriers[i].StateAfter) = (barriers[i].StateAfter, barriers[i].StateBefore);
        D3D12Video.ResourceBarrier(_list, (uint)n, barriers);
        Com.Check(D3D12Video.Close(_list), "ID3D12VideoDecodeCommandList::Close");

        // B3 / F12: the slots this decode writes or reads may still be copied out on the copy queue: it waits on the GPU for those copies
        // only (not the CPU, and not copies out of slots it leaves alone).
        Dx12Fence? copies = null;
        var copied = 0UL;
        for (var i = 0; i < _slots; i++)
        {
            if ((i == slot || _dpbState[i].Reference) && _dpbState[i].CopyFence is { } fence && fence.Completed < _dpbState[i].Copied && _dpbState[i].Copied > copied)
                (copies, copied) = (fence, _dpbState[i].Copied);
        }

        // 0x119 fix: GPU wait, execute and signal under the queue's submit lock (on AMD one queue for every decoder, in-flight capped).
        _lastSubmitted = _queue.SubmitDecode(_list, copies, copied);
        for (var i = 0; i < _slots; i++)
        {
            if (i == slot || _dpbState[i].Reference)
                _dpbState[i].Touched = _lastSubmitted;
        }

        _allocatorDone[_current] = _lastSubmitted;
        PicturesDecoded++;
    }

    private void EnsureBitstream(ulong size)
    {
        if (_bitstreamSize[_current] >= size)
            return;
        var capacity = Math.Max(size, 1UL << 20);
        capacity = Math.Max(capacity, _bitstreamSize[_current] * 2);
        ReleaseBitstream(_current);

        // Pass 6.0B3: GPU_UPLOAD (in COMMON: the decode queue promotes it to VIDEO_DECODE_READ) within the budget, else UPLOAD, silently.
        _bitstreams[_current] = _gpu.CreateUploadBuffer(capacity, "HandPeg video bitstream", out _bitstreamGpu[_current]);
        try
        {
            Com.Check(new D3D12ResourceRef(_bitstreams[_current]).Map(writeOnly: true, out var mapped), "ID3D12Resource::Map (video bitstream)");
            _bitstreamData[_current] = (byte*)mapped;
        }
        catch
        {
            _gpu.ReleaseUploadBuffer(ref _bitstreams[_current], capacity, _bitstreamGpu[_current]);
            _bitstreamGpu[_current] = false;
            throw;
        }

        _bitstreamSize[_current] = capacity;
    }

    // Frees allocator `i`'s bitstream buffer (its decode is done: the allocator ring waited for it) and returns its GPU_UPLOAD budget.
    private void ReleaseBitstream(int i)
    {
        if (_bitstreams[i] == 0)
            return;
        new D3D12ResourceRef(_bitstreams[i]).Unmap();
        _gpu.ReleaseUploadBuffer(ref _bitstreams[i], _bitstreamSize[i], _bitstreamGpu[i]);
        _bitstreamData[i] = null;
        (_bitstreamSize[i], _bitstreamGpu[i]) = (0, false);
    }

    // Review F3: a GPU_UPLOAD bitstream a timed-out Dispose retired, holding its budget reservation until the decode and copy fences pass.
    private sealed class RetiredUpload(Dx12Device gpu, nint buffer, ulong bytes, nint decode, ulong decodeValue, nint copy, ulong copyValue)
    {
        public readonly Dx12Device Gpu = gpu;
        public readonly ulong Bytes = bytes, DecodeValue = decodeValue, CopyValue = copyValue;
        public nint Buffer = buffer, DecodeFence = decode, CopyFence = copy;
    }

    private static readonly List<RetiredUpload> RetiredUploads = [];

    // Moves the GPU_UPLOAD bitstreams (with their reservations) to RetiredUploads, behind this decoder's last decode and copy (fences AddRef'd
    // as RetireAll does); UPLOAD ones stay for RetireAll. Called before RetireAll, which clears the fence values.
    private void RetireUploads()
    {
        var (decode, copy) = (_queue.Fence.Pointer, _copyFence?.Pointer ?? 0);
        for (var i = 0; i < Allocators; i++)
        {
            if (!_bitstreamGpu[i] || _bitstreams[i] == 0)
                continue;
            Com.AddRef(decode);
            Com.AddRef(copy);
            lock (RetirementGate)
                RetiredUploads.Add(new RetiredUpload(_gpu, _bitstreams[i], _bitstreamSize[i], decode, _lastSubmitted, copy, _copyValue));
            _bitstreams[i] = 0;
            _bitstreamData[i] = null;
            (_bitstreamSize[i], _bitstreamGpu[i]) = (0, false);
        }
    }

    // Frees the retired GPU_UPLOAD bitstreams whose fences passed (or whose device is removed) and only then returns their reservations.
    private static void SweepRetiredUploads()
    {
        List<RetiredUpload>? done = null;
        lock (RetirementGate)
        {
            for (var i = RetiredUploads.Count - 1; i >= 0; i--)
            {
                var upload = RetiredUploads[i];
                if (!Passed(upload.DecodeFence, upload.DecodeValue) || !Passed(upload.CopyFence, upload.CopyValue))
                    continue;
                (done ??= []).Add(upload);
                RetiredUploads.RemoveAt(i);
            }
        }

        foreach (var upload in done ?? [])
        {
            upload.Gpu.ReleaseUploadBuffer(ref upload.Buffer, upload.Bytes, gpuUpload: true);
            Com.Release(ref upload.DecodeFence);
            Com.Release(ref upload.CopyFence);
        }
    }

    private void ReleaseDecoder()
    {
        Com.Release(ref _dpb);
        Com.Release(ref _out);
        ReleaseScaled();
        Com.Release(ref _heap);
        Com.Release(ref _decoder);
        _codedWidth = _codedHeight = _slots = 0;
        (_outScale, _histogramComponents) = (null, 0);
    }

    public void Dispose()
    {
        // Objects the GPU may still read (a decode, or B3 a picture copy out of the DPB or the handoff) are retired, never freed under it, when
        // it does not finish (0x119 fix: released by SweepRetired once their fences pass). Fence.Wait never throws on a removed device.
        var busy = (_lastSubmitted != 0 && !_queue.Fence.Wait(_lastSubmitted, 2000))
                   || (_copyFence is { } copies && !copies.Wait(_copyValue, 2000));
        if (busy && _gpu.CaptureRemoval() >= 0)
        {
            GpuNativeBreadcrumbs.Mark("D3D12Video", "a decoder was disposed with its decode still running: its objects are retired");

            // Review F3: GPU_UPLOAD bitstreams retire with their reservations (released together once the fences pass); RetireAll takes the rest.
            // Pass 6.0.3: the scaled output arrays retire first, behind the same fences (RetireAll clears their values).
            RetireUploads();
            RetireScaled();
            RetireAll();
            SweepRetired();
            SweepRetiredUploads();
            return;
        }

        Com.Release(ref _list1);

        ReleaseDecoder();

        // Its copies passed above (or the device is gone): the handoff array goes without ReleaseHandoff's wait.
        _handoff.Clear();
        _handoffOut = 0;
        _handoffDecoded = 0;
        Com.Release(ref _handoffDpb);
        ReleaseHandoffScaled();
        for (var i = 0; i < Allocators; i++)
        {
            ReleaseBitstream(i);
            Com.Release(ref _allocators[i]);
        }

        Com.Release(ref _list);
        Com.Release(ref _video);
        SweepRetired();
        SweepRetiredUploads();
    }
}
