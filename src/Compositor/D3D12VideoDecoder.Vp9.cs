using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Native;

namespace HandPegApp.Compositor;

// ----- Pass 6.0A5 (A6): native D3D12 Video VP9 Profile 0 / 2 -----
// Each container sample is a frame or a superframe (Vp9Superframe); each frame's uncompressed header (Vp9Header) fills
// DXVA_PicParams_VP9 and the whole frame goes to the accelerator as one slice. Eight reference slots (ref_frame_map) name DPB slots; frames
// leave in decode order (VP9 does not reorder): shown frames at once, hidden ones only as references until a show_existing_frame shows
// one. A key frame of a new size or bit depth remakes the decoder; a size change between key frames, a missing reference profile or a
// refused stream (4:4:4, 4:2:2, RGB, 12-bit) throws, and MfVideoDecoder decodes the source instead (A4, NoNative).
internal sealed unsafe partial class D3D12VideoDecoder
{
    // Eight reference slots, the frame being decoded, and two pictures out for copying.
    private const int Vp9Slots = 11;

    private readonly Vp9State _vp9 = new();
    private readonly int[] _vp9Map = [-1, -1, -1, -1, -1, -1, -1, -1];

    // Shown VP9 pictures in decode (= presentation) order, each with its own sample's time (a slot may be shown twice).
    private readonly Queue<DecodedPicture> _shown = new();

    /// <summary>
    /// The 6.0A5 decode capabilities of <paramref name="gpu"/> (NextGenControl.Capabilities): native VP9 Profile 0 and Profile 2. AV1
    /// Profile 0 is not published: its picture builder has not landed, so AV1 decodes through Media Foundation on every device.
    /// </summary>
    public static NextGenCapability Capabilities(Dx12Device gpu)
    {
        if (Unavailable(gpu) is not null)
            return NextGenCapability.None;
        var video = Com.Query(gpu.DevicePointer, Iid.D3D12VideoDevice);
        if (video == 0)
            return NextGenCapability.None;
        try
        {
            var found = NextGenCapability.None;
            if (Probe(video, D3D12Video.ProfileVp9, 1920, 1080, false, out _, out _))
                found |= NextGenCapability.Vp9Decode;
            if (Probe(video, D3D12Video.ProfileVp9Profile2, 1920, 1080, true, out _, out _))
                found |= NextGenCapability.Vp9Profile2;
            return found;
        }
        finally
        {
            Com.Release(ref video);
        }
    }

    private void DecodeVp9(ReadOnlySpan<byte> sample, long time, long duration)
    {
        Span<(int Start, int Length)> frames = stackalloc (int, int)[8];
        var count = Vp9Superframe.Split(sample, frames);
        for (var i = 0; i < count; i++)
            DecodeVp9Frame(sample.Slice(frames[i].Start, frames[i].Length), time, duration);
    }

    private void DecodeVp9Frame(ReadOnlySpan<byte> frame, long time, long duration)
    {
        var header = Vp9Header.Parse(frame, _vp9, out var unsupported);
        if (header is null)
        {
            if (unsupported is not null)
                throw new GpuException(Com.Unsupported, unsupported);
            return; // a malformed or truncated frame: skipped (decoders conceal; the next key frame resynchronises)
        }

        if (header.ShowExisting)
        {
            // An earlier (hidden) frame shown now: no decode, its slot goes out again with this sample's time.
            if (_haveKey && _vp9Map[header.ShowIndex] is var existing and >= 0)
                ShowVp9(existing, time, duration, key: false);
            return;
        }

        if (header.KeyFrame)
            _haveKey = true;
        else if (!_haveKey)
            return; // joined mid-stream (start, seek): frames wait for the key frame

        var tenBit = header.BitDepth > 8;
        if (_decoder == 0 || header.Width != _codedWidth || header.Height != _codedHeight || tenBit != _tenBit)
        {
            if (!header.KeyFrame)
                throw new GpuException(Com.Unsupported, "A VP9 frame changes size or bit depth between key frames");
            if (!Configure(header.Width, header.Height, tenBit, tenBit ? D3D12Video.ProfileVp9Profile2 : D3D12Video.ProfileVp9, Vp9Slots, out var why))
                throw new GpuException(Com.Unsupported, why);
            Array.Fill(_vp9Map, -1);
            _shown.Clear(); // pictures of the old DPB nobody took (none while the caller drains between samples)
            SetCrop(0, 0, header.Width, header.Height);
        }

        var pp = default(DxvaPicParamsVp9);
        for (var i = 0; i < 3; i++)
        {
            var reference = header.FrameIsIntra ? -1 : _vp9Map[header.RefIndex[i]];
            if (!header.FrameIsIntra && reference < 0)
                return; // a reference this decoder never saw (a stream joined mid-GOP): skipped until the next key frame
            pp.FrameRefs[i] = reference >= 0 ? (byte)reference : (byte)0xFF;
            pp.RefFrameSignBias[i + 1] = (sbyte)header.SignBias[i];
        }

        var slot = FreeSlot();
        var usePrevMvs = !header.FrameIsIntra && !header.ErrorResilient && _vp9.HaveLast && _vp9.LastShowFrame
                         && _vp9.LastWidth == header.Width && _vp9.LastHeight == header.Height;
        pp.CurrPic = (byte)slot;
        pp.Profile = (byte)header.Profile;
        pp.FormatAndPictureInfoFlags = (ushort)((header.KeyFrame ? 0 : 1) | (header.ShowFrame ? 1 << 1 : 0) | (header.ErrorResilient ? 1 << 2 : 0) | (1 << 3) | (1 << 4)
            | (header.RefreshContext ? 1 << 6 : 0) | (header.ParallelMode ? 1 << 7 : 0) | (header.IntraOnly ? 1 << 8 : 0) | (header.ContextIndex << 9)
            | (header.ResetContext << 11) | (!header.KeyFrame && header.HighPrecisionMv ? 1 << 13 : 0));
        (pp.Width, pp.Height) = ((uint)header.Width, (uint)header.Height);
        pp.BitDepthMinus8Luma = pp.BitDepthMinus8Chroma = (byte)(header.BitDepth - 8);
        pp.InterpFilter = (byte)header.InterpFilter;
        for (var i = 0; i < 8; i++)
        {
            var mapped = _vp9Map[i];
            pp.RefFrameMap[i] = mapped >= 0 ? (byte)mapped : (byte)0xFF;
            pp.RefFrameCodedWidth[i] = mapped >= 0 ? (uint)_vp9.RefSizes[i].Width : 0;
            pp.RefFrameCodedHeight[i] = mapped >= 0 ? (uint)_vp9.RefSizes[i].Height : 0;
        }

        (pp.FilterLevel, pp.SharpnessLevel) = ((sbyte)header.FilterLevel, (sbyte)header.Sharpness);
        pp.ControlInfoFlags = (byte)((header.DeltaEnabled ? 1 : 0) | (header.DeltaUpdate ? 2 : 0) | (usePrevMvs ? 4 : 0));
        for (var i = 0; i < 4; i++)
            pp.RefDeltas[i] = (sbyte)_vp9.RefDeltas[i];
        for (var i = 0; i < 2; i++)
            pp.ModeDeltas[i] = (sbyte)_vp9.ModeDeltas[i];
        pp.BaseQindex = (short)header.BaseQ;
        (pp.YDcDeltaQ, pp.UvDcDeltaQ, pp.UvAcDeltaQ) = ((sbyte)header.YDc, (sbyte)header.UvDc, (sbyte)header.UvAc);
        pp.SegmentInfoFlags = (byte)((header.SegEnabled ? 1 : 0) | (header.SegUpdateMap ? 2 : 0) | (header.SegTemporal ? 4 : 0) | (_vp9.SegAbsDelta ? 8 : 0));
        for (var i = 0; i < 7; i++)
            pp.SegmentTreeProbs[i] = _vp9.TreeProbs[i];
        for (var i = 0; i < 3; i++)
            pp.SegmentPredProbs[i] = header.SegTemporal ? _vp9.PredProbs[i] : (byte)255;
        for (var i = 0; i < 8; i++)
        {
            pp.SegmentFeatureMask[i] = (byte)((_vp9.FeatureEnabled[i, 0] ? 1 : 0) | (_vp9.FeatureEnabled[i, 1] ? 2 : 0) | (_vp9.FeatureEnabled[i, 2] ? 4 : 0)
                | (_vp9.FeatureEnabled[i, 3] ? 8 : 0));
            for (var j = 0; j < 3; j++)
                pp.SegmentFeatureData[i * 4 + j] = (short)_vp9.FeatureData[i, j];
        }

        (pp.Log2TileCols, pp.Log2TileRows) = ((byte)header.TileColsLog2, (byte)header.TileRowsLog2);
        pp.UncompressedHeaderSizeByteAligned = (ushort)header.UncompressedSize;
        pp.FirstPartitionSize = (ushort)header.CompressedSize;
        pp.StatusReportFeedbackNumber = ++_feedback;

        // The whole frame is the one slice (no start code): the accelerator finds the compressed header and tiles from the sizes above.
        _slices.Clear();
        _slices.Add((0, frame.Length));
        Submit(frame, slot, &pp, (uint)sizeof(DxvaPicParamsVp9), null, 0);

        for (var i = 0; i < 8; i++)
        {
            if ((header.RefreshFlags & (1 << i)) != 0)
                (_vp9Map[i], _vp9.RefSizes[i]) = (slot, (header.Width, header.Height));
        }

        _dpbState[slot] = new Slot { Busy = true, Epoch = _epoch, Time = time, Duration = duration, Key = header.KeyFrame, Decoded = _lastSubmitted, Touched = _lastSubmitted };
        MarkVp9References();
        (_vp9.LastWidth, _vp9.LastHeight, _vp9.LastShowFrame, _vp9.HaveLast) = (header.Width, header.Height, header.ShowFrame, true);
        if (header.ShowFrame)
            ShowVp9(slot, time, duration, header.KeyFrame);
        else if (!_dpbState[slot].Reference)
            _dpbState[slot].Busy = false; // hidden and kept by no reference slot: nothing will show it
    }

    // A slot is a reference while a reference slot names it, busy while referenced or out for copying.
    private void MarkVp9References()
    {
        for (var i = 0; i < _slots; i++)
        {
            ref var s = ref _dpbState[i];
            s.ShortRef = Array.IndexOf(_vp9Map, i) >= 0;
            s.Busy = s.ShortRef || s.Output;
        }
    }

    private void ShowVp9(int slot, long time, long duration, bool key)
    {
        ref var s = ref _dpbState[slot];
        (s.Output, s.Busy) = (true, true);
        s.Shows++;
        _shown.Enqueue(new DecodedPicture(slot, time, duration, key, s.Decoded));
    }

    // A seek (Flush): the reference slots and the carried state are forgotten.
    private void ResetVp9()
    {
        Array.Fill(_vp9Map, -1);
        _shown.Clear();
        _vp9.Reset();
    }
}
