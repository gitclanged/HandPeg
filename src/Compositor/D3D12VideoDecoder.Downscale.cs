using HandPegApp.Compositor.Native;
using HandPegApp.Services;

namespace HandPegApp.Compositor;

// ----- Pass 6.0.3: DecodeFrame1 output downscaling of live playback tiles -----
//
// A decode lane asks for pictures at 1/2 or 1/4 size (OutputDivisor: DecoderPool's SourceState.WantedDivisor) while a small tile plays. Each
// picture decodes at the coarsest divisor not above the ask that the device makes exactly for the sequence: the driver offers post-processing
// (D3D12_VIDEO_DECODE_CONFIGURATION_FLAG_POST_PROCESSING_SUPPORTED), the conversion's scale range and flags admit the size
// (D3D12_FEATURE_VIDEO_DECODE_CONVERSION_SUPPORT), the size is the decode size divided with no rounding (so the crop maps straight; a 32-line
// height alignment kept) and the visible picture's divided crop lies inside it; else it decodes at full size. The reference picture always
// decodes into the DPB at full size (later pictures predict from it): DecodeFrame1's conversion output writes the scaled picture into that
// divisor's array beside it, one slice per DPB slot (made on first use, released with the decoder, retired behind its fences by a busy
// Dispose, handed off with the sequence's last pictures, A5). A decoder that is not reference-only takes DecodeFrame1 for its scaled pictures
// only. VP9 (show_existing_frame shows a slot again) always decodes full size, as does anything in doubt: a bad DecodeFrame1 can hang the card.
internal sealed unsafe partial class D3D12VideoDecoder
{
    /// <summary>
    /// Planned <c>DecodeFrame1</c> conversion output dimensions and proportional visible crop mapping into the scaled array.
    /// Pure; verified by goldens.
    /// </summary>
    internal readonly record struct DownscalePlan(int ScaledWidth, int ScaledHeight, int CropLeft, int CropTop, int CopyWidth, int CopyHeight);

    // The 1/2 and 1/4 output arrays (index 0, 1) and their planned sizes/crops; the handoff's while its pictures are out (A5).
    private readonly nint[] _scaled = new nint[2], _handoffScaled = new nint[2];
    private readonly (int Width, int Height)[] _scaledSize = new (int, int)[2], _handoffScaledSize = new (int, int)[2];
    private readonly DownscalePlan[] _scaledPlan = new DownscalePlan[2], _handoffScaledPlan = new DownscalePlan[2];

    // Each DPB slot's divisor at its last decode (Submit), read for the pictures TryTake and HandOff hand out.
    private readonly int[] _slotDivisor = new int[MaxSlots];

    // The sequence's decode (DPB) size, format and configuration flags (Configure), its conversion scale range once probed, and whether
    // downscaling is off for it (no post-processing, DecodeFrame1, conversion or output array).
    private int _decodeWidth, _decodeHeight, _outputDivisor = 1;
    private uint _decodeFormat, _decodeFlags;
    private VideoScaleSupport? _scaleSupport;
    private bool _scaleProbed, _scaleOff;

    /// <summary>
    /// The output divisor the decode lane wants for the pictures it decodes next (1 native, 2 or 4; any other value is 1): each picture takes
    /// the coarsest of 4 and 2 not above it that this sequence's decode output conversion makes exactly, else 1 (its
    /// <see cref="DecodedPicture.Divisor"/>). Set and used on the lane thread that owns the decoder.
    /// </summary>
    public int OutputDivisor
    {
        get => _outputDivisor;
        set => _outputDivisor = value is 2 or 4 ? value : 1;
    }

    // Configure: a new sequence's decode size, format and flags; its scale range is probed again at its first downscaled picture.
    private void NoteDecodeSize(int width, int height, uint format, uint flags) =>
        (_decodeWidth, _decodeHeight, _decodeFormat, _decodeFlags, _scaleSupport, _scaleProbed, _scaleOff) = (width, height, format, flags, null, false, false);

    // Submit: the picture's divisor (recorded for its slot) and the conversion output it writes: _out and its size at 1 (none for a decoder
    // decoding into the DPB itself), else the divisor's array.
    private (nint Texture, int Width, int Height) ConversionOutput(int slot)
    {
        var divisor = SubmitDivisor();
        _slotDivisor[slot] = divisor;
        if (divisor == 1)
            return (_out, _outWidth, _outHeight);
        var (width, height) = _scaledSize[divisor == 2 ? 0 : 1];
        return (_scaled[divisor == 2 ? 0 : 1], width, height);
    }

    // The coarsest divisor not above OutputDivisor the sequence's conversion makes cleanly, with its array made; 1 on any doubt.
    private int SubmitDivisor()
    {
        if (_outputDivisor == 1 || _codec == NativeCodec.Vp9 || _scaleOff || (!_scaleProbed && !ProbeScale()))
            return 1;
        for (var divisor = _outputDivisor; divisor > 1; divisor /= 2)
        {
            if (TryPlanFor(divisor, out var plan))
                return EnsureScaled(divisor, plan) ? divisor : 1;
        }

        return 1;
    }

    // Once per sequence: post-processing offered, DecodeFrame1 (queried now for a decoder that is not reference-only) and the conversion's
    // scale range (a reference-only decoder's from Configure); downscaling stays off for the sequence without any of them.
    private bool ProbeScale()
    {
        _scaleProbed = true;
        if ((_decodeFlags & D3D12Video.ConfigPostProcessing) != 0)
        {
            if (_out != 0)
            {
                _scaleSupport = _outScale;
            }
            else
            {
                if (_list1 == 0)
                    _list1 = Com.Query(_list, D3D12Video.IidDecodeCommandList1);
                if (_list1 != 0 && ProbeConversion(_video, _profile, _decodeWidth, _decodeHeight, _decodeFormat, out var scale))
                    _scaleSupport = scale;
            }
        }
        else
        {
            AppLog.WriteOnce(
                FormattableString.Invariant($"d3d12-video-no-postproc:{_gpu.AdapterLuid:X}"),
                FormattableString.Invariant($"D3D12 Video: {_gpu.AdapterName} (LUID 0x{_gpu.AdapterLuid:X}) lacks POST_PROCESSING_SUPPORTED; live tile downscale stays at native size."));
        }

        _scaleOff = _scaleSupport is null || _list1 == 0;
        return !_scaleOff;
    }

    private bool TryPlanFor(int divisor, out DownscalePlan plan)
    {
        plan = default;
        return _scaleSupport is { } scale
               && TryPlanDownscale(_decodeWidth, _decodeHeight, _crop.Left, _crop.Top, _crop.Width, _crop.Height, _decodeFlags, scale, divisor, out plan);
    }

    /// <summary>
    /// Plans a <c>DecodeFrame1</c> scaled output array for <paramref name="divisor"/> (2 or 4): when
    /// <see cref="D3D12Video.ConfigHeightAlignment32"/> is set and <c>decodeHeight / divisor</c> is not 32-line aligned (e.g. 2560x1440 / 2
    /// = 720, / 4 = 360; 1920x1088 / 4 = 272), tries aligning conversion height up then down to the nearest 32-line boundary admitted by
    /// <paramref name="scale"/> while preserving exact proportional visible crop mapping in <see cref="CopyRegion"/>. Pure; goldens.
    /// </summary>
    internal static bool TryPlanDownscale(
        int decodeWidth,
        int decodeHeight,
        int cropLeft,
        int cropTop,
        int cropWidth,
        int cropHeight,
        uint decodeFlags,
        in VideoScaleSupport scale,
        int divisor,
        out DownscalePlan plan)
    {
        plan = default;
        if (divisor is not (2 or 4) || decodeWidth <= 0 || decodeHeight <= 0 || cropWidth <= 0 || cropHeight <= 0)
            return false;

        var (baseWidth, baseHeight) = DecodeDownscale.Output(decodeWidth, decodeHeight, divisor);
        if (baseWidth * divisor != decodeWidth || baseHeight * divisor != decodeHeight || baseWidth < 64 || baseHeight < 64)
            return false;

        var align32 = (decodeFlags & D3D12Video.ConfigHeightAlignment32) != 0;
        Span<int> heights = stackalloc int[2];
        var candidateCount = 0;
        if (!align32 || (baseHeight & 31) == 0)
        {
            heights[candidateCount++] = baseHeight;
        }
        else
        {
            var up = (baseHeight + 31) & ~31;
            var down = baseHeight & ~31;
            if (up <= decodeHeight && up >= 64)
                heights[candidateCount++] = up;
            if (down >= 64 && down != up)
                heights[candidateCount++] = down;
        }

        for (var i = 0; i < candidateCount; i++)
        {
            var scaledWidth = baseWidth;
            var scaledHeight = heights[i];
            if (!D3D12Video.ScaleAllows(scale, decodeWidth, decodeHeight, scaledWidth, scaledHeight))
                continue;

            var left = (int)((long)cropLeft * scaledWidth / decodeWidth) & ~1;
            var top = (int)((long)cropTop * scaledHeight / decodeHeight) & ~1;
            var copyWidth = cropLeft == 0 && cropWidth == decodeWidth
                ? scaledWidth
                : Math.Max(2, (int)Math.Round(cropWidth * (double)scaledWidth / decodeWidth) & ~1);
            var copyHeight = cropTop == 0 && cropHeight == decodeHeight
                ? scaledHeight
                : Math.Max(2, (int)Math.Round(cropHeight * (double)scaledHeight / decodeHeight) & ~1);

            if (left >= 0 && top >= 0 && copyWidth >= 64 && copyHeight >= 64 && left + copyWidth <= scaledWidth && top + copyHeight <= scaledHeight)
            {
                plan = new DownscalePlan(scaledWidth, scaledHeight, left, top, copyWidth, copyHeight);
                return true;
            }
        }

        return false;
    }

    // The divisor's output array (one slice per DPB slot, the DPB's format), made on first use; false, and downscaling off for the sequence,
    // when it cannot be made (the picture decodes at full size instead of failing).
    private bool EnsureScaled(int divisor, in DownscalePlan plan)
    {
        var at = divisor == 2 ? 0 : 1;
        if (_scaled[at] != 0)
            return true;
        var (width, height) = (plan.ScaledWidth, plan.ScaledHeight);
        var desc = D3D12.Texture2D(width, height, _decodeFormat, D3D12.ResourceFlagNone, 1, (ushort)_slots);
        var hr = _gpu.Device.CreateCommittedResource(D3D12.Heap(D3D12.HeapTypeDefault), D3D12.HeapFlagNone, desc, D3D12.StateCommon, null, out _scaled[at]);
        if (hr < 0)
        {
            _scaled[at] = 0;
            if (Com.IsDeviceLost(hr))
                throw new GpuException(hr, "CreateCommittedResource (video decode scaled output)");
            _scaleOff = true;
            AppLog.Write($"D3D12 Video: no 1/{divisor} decode output array ({width}x{height}, 0x{hr:X8}); the sequence decodes at full size");
            return false;
        }

        D3D12.Name(_scaled[at], divisor == 2 ? "HandPeg D3D12 video decode output 1/2" : "HandPeg D3D12 video decode output 1/4");
        _gpu.CountTexture();
        _scaledSize[at] = (width, height);
        _scaledPlan[at] = plan;
        return true;
    }

    // A downscaled picture's planes in its divisor's array (the handoff's for a handed-off picture, slot + MaxSlots).
    private (nint Resource, uint Luma, uint Chroma) ScaledPlanes(int slot, int divisor)
    {
        var at = divisor == 2 ? 0 : 1;
        return slot >= MaxSlots
            ? (_handoffScaled[at], (uint)(slot - MaxSlots), (uint)(slot - MaxSlots + _handoffSlots))
            : (_scaled[at], (uint)slot, (uint)(slot + _slots));
    }

    /// <summary>Target texture size for <see cref="CopyToAsync"/> (matches <see cref="CopyRegion"/>, including 32-line aligned heights).</summary>
    public (int Width, int Height) CopySize(int slot, int divisor, int width, int height)
    {
        var (_, _, copyWidth, copyHeight) = CopyRegion(slot, divisor, width, height);
        return (copyWidth, copyHeight);
    }

    // CopyToAsync's source rectangle: the visible crop mapped into the scaled array (exact proportional mapping for 32-line aligned heights),
    // never past the array bounds.
    private (int Left, int Top, int Width, int Height) CopyRegion(int slot, int divisor, int width, int height)
    {
        if (divisor <= 1)
            return (CropLeft, CropTop, width, height);
        var at = divisor == 2 ? 0 : 1;
        var plan = slot >= MaxSlots ? _handoffScaledPlan[at] : _scaledPlan[at];
        var (arrayWidth, arrayHeight) = slot >= MaxSlots ? _handoffScaledSize[at] : _scaledSize[at];
        if (plan.CopyWidth > 0 && plan.CopyHeight > 0 && arrayWidth > 0 && arrayHeight > 0)
            return (plan.CropLeft, plan.CropTop, Math.Max(Math.Min(plan.CopyWidth, arrayWidth - plan.CropLeft), 0), Math.Max(Math.Min(plan.CopyHeight, arrayHeight - plan.CropTop), 0));
        var (left, top) = (CropLeft / divisor & ~1, CropTop / divisor & ~1);
        var (scaledWidth, scaledHeight) = DecodeDownscale.Output(width, height, divisor);
        return (left, top, Math.Max(Math.Min(scaledWidth, arrayWidth - left), 0), Math.Max(Math.Min(scaledHeight, arrayHeight - top), 0));
    }

    // HandOff (A5): the output arrays go with the handoff (its pictures are copied from where their decodes wrote them); ReleaseDecoder leaves
    // them. The handoff before it was released first.
    private void HandOffScaled()
    {
        for (var at = 0; at < 2; at++)
        {
            (_handoffScaled[at], _handoffScaledSize[at], _handoffScaledPlan[at]) = (_scaled[at], _scaledSize[at], _scaledPlan[at]);
            (_scaled[at], _scaledSize[at], _scaledPlan[at]) = (0, default, default);
        }
    }

    // ReleaseHandoff and Dispose: after the handoff's last decode and copy.
    private void ReleaseHandoffScaled()
    {
        for (var at = 0; at < 2; at++)
        {
            Com.Release(ref _handoffScaled[at]);
            (_handoffScaledSize[at], _handoffScaledPlan[at]) = (default, default);
        }
    }

    // ReleaseDecoder: after the decoder's last decode and copy (Configure waits first; Dispose releases only an idle decoder).
    private void ReleaseScaled()
    {
        for (var at = 0; at < 2; at++)
        {
            Com.Release(ref _scaled[at]);
            (_scaledSize[at], _scaledPlan[at]) = (default, default);
        }
    }

    // A busy Dispose: the output arrays (and the handoff's) retire behind this decoder's last decode and copy, like RetireAll's bundle (called
    // before it, which clears those fence values).
    private void RetireScaled()
    {
        var objects = new List<nint>(4);
        for (var at = 0; at < 2; at++)
        {
            if (_scaled[at] != 0)
                objects.Add(_scaled[at]);
            if (_handoffScaled[at] != 0)
                objects.Add(_handoffScaled[at]);
            (_scaled[at], _handoffScaled[at], _scaledSize[at], _handoffScaledSize[at], _scaledPlan[at], _handoffScaledPlan[at]) = (0, 0, default, default, default, default);
        }

        if (objects.Count == 0)
            return;
        var (decode, copy) = (_queue.Fence.Pointer, _copyFence?.Pointer ?? 0);
        Com.AddRef(decode);
        Com.AddRef(copy);
        lock (RetirementGate)
            Retirement.Add(new RetiredObjects(decode, _lastSubmitted, copy, _copyValue, [.. objects]));
    }
}
