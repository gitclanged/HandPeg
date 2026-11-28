namespace HandPegApp.Compositor.Native;

// ----- VP9 (VP9 Bitstream & Decoding Process Specification 0.6): superframes and the uncompressed header DXVA_PicParams_VP9 takes -----
//
// Pass 6.0A5 (A6): the accelerator parses the compressed header and the tiles itself; the host gives it the uncompressed header's fields
// and the state they carry from frame to frame (loop filter deltas, segmentation, reference sizes). Profiles 0 and 2 (8- and 10-bit 4:2:0)
// only: 4:4:4 / 4:2:2 (Profiles 1, 3), RGB and 12-bit streams are refused, so MfVideoDecoder decodes them.

/// <summary>An MSB-first bit reader over one VP9 frame: f(n) and su(n); reads past the end give zeros and set <see cref="Overrun"/>.</summary>
internal ref struct Vp9Bits(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;

    public int Position { get; private set; }

    public readonly bool Overrun => Position > _data.Length * 8;

    public int Bit()
    {
        var at = Position++;
        return at >> 3 < _data.Length ? (_data[at >> 3] >> (7 - (at & 7))) & 1 : 0;
    }

    public int Bits(int count)
    {
        var value = 0;
        for (var i = 0; i < count; i++)
            value = (value << 1) | Bit();
        return value;
    }

    /// <summary>su(n): a magnitude of n bits, then its sign.</summary>
    public int Signed(int count)
    {
        var value = Bits(count);
        return Bit() != 0 ? -value : value;
    }
}

internal static class Vp9Superframe
{
    /// <summary>
    /// The frames of one container sample (Annex B): a superframe's, listed by the index at its end, else the sample itself. A malformed
    /// index (a zero or overrunning entry, or entries not filling the payload exactly) gives none: the caller skips the sample.
    /// </summary>
    public static int Split(ReadOnlySpan<byte> data, Span<(int Start, int Length)> frames)
    {
        if (data.IsEmpty || frames.IsEmpty)
            return 0;
        var marker = data[^1];
        if ((marker & 0xE0) == 0xC0)
        {
            var count = (marker & 7) + 1;
            var size = ((marker >> 3) & 3) + 1;
            var index = 2 + size * count;
            if (data.Length >= index && data[^index] == marker)
            {
                // W1-FIX F6: entry lengths are unsigned (a four-byte one may set bit 31) and each must fit what is left of the payload
                // before it is cast; an entry that is zero or overruns, or entries that do not fill the payload exactly, reject the whole
                // index: the sample is skipped (as a malformed frame is), never sliced out of bounds.
                var payload = data.Length - index;
                if (count > frames.Length)
                    return 0;
                var (n, at, entries) = (0, 0L, payload + 1);
                for (var i = 0; i < count; i++)
                {
                    uint length = 0;
                    for (var b = 0; b < size; b++)
                        length |= (uint)data[entries + i * size + b] << (8 * b);
                    if (length == 0 || length > (ulong)(payload - at))
                        return 0;
                    frames[n++] = ((int)at, (int)length);
                    at += length;
                }

                return at == payload ? n : 0;
            }
        }

        frames[0] = (0, data.Length);
        return 1;
    }
}

/// <summary>What one VP9 frame's uncompressed header says (6.2), as DXVA takes it.</summary>
internal sealed class Vp9Header
{
    public int Profile, BitDepth = 8;
    public bool ShowExisting;
    public int ShowIndex;
    public bool KeyFrame, ShowFrame, ErrorResilient, IntraOnly;
    public int ResetContext, RefreshFlags;
    public readonly int[] RefIndex = new int[3];
    public readonly int[] SignBias = new int[3];
    public int Width, Height;
    public bool HighPrecisionMv;

    /// <summary>DXVA's (libvpx's) filter numbering: 0 EIGHTTAP, 1 EIGHTTAP_SMOOTH, 2 EIGHTTAP_SHARP, 3 BILINEAR, 4 SWITCHABLE.</summary>
    public int InterpFilter;

    public bool RefreshContext, ParallelMode;
    public int ContextIndex;
    public int FilterLevel, Sharpness;
    public bool DeltaEnabled, DeltaUpdate;
    public int BaseQ, YDc, UvDc, UvAc;
    public bool SegEnabled, SegUpdateMap, SegTemporal;
    public int TileColsLog2, TileRowsLog2;

    /// <summary>header_size_in_bytes (the compressed header) and the uncompressed header's size rounded up to bytes.</summary>
    public int CompressedSize, UncompressedSize;

    public bool FrameIsIntra => KeyFrame || IntraOnly;

    private static readonly int[] FeatureBits = [8, 6, 2, 0];
    private static readonly bool[] FeatureSigned = [true, true, false, false];

    /// <summary>
    /// Parses <paramref name="frame"/>'s uncompressed header, updating the stream state it carries (<paramref name="state"/>). Null with
    /// <paramref name="unsupported"/> for what this decoder refuses, null alone for a malformed or truncated header.
    /// </summary>
    public static Vp9Header? Parse(ReadOnlySpan<byte> frame, Vp9State state, out string? unsupported)
    {
        unsupported = null;
        var r = new Vp9Bits(frame);
        var h = new Vp9Header();
        if (r.Bits(2) != 2)
            return null;
        var low = r.Bit();
        h.Profile = (r.Bit() << 1) | low;
        if (h.Profile == 3)
            r.Bit();
        if (h.Profile is 1 or 3)
        {
            unsupported = "VP9 4:4:4 / 4:2:2 (Profile 1 or 3)";
            return null;
        }

        if (r.Bit() == 1)
        {
            (h.ShowExisting, h.ShowIndex) = (true, r.Bits(3));
            return h;
        }

        h.KeyFrame = r.Bit() == 0;
        h.ShowFrame = r.Bit() == 1;
        h.ErrorResilient = r.Bit() == 1;
        if (h.KeyFrame)
        {
            if (!SyncCode(ref r) || !ColorConfig(ref r, h, out unsupported))
                return null;
            FrameSize(ref r, h);
            RenderSize(ref r);
            h.RefreshFlags = 0xFF;
        }
        else
        {
            h.IntraOnly = !h.ShowFrame && r.Bit() == 1;
            h.ResetContext = h.ErrorResilient ? 0 : r.Bits(2);
            if (h.IntraOnly)
            {
                if (!SyncCode(ref r))
                    return null;
                if (h.Profile > 0 && !ColorConfig(ref r, h, out unsupported))
                    return null;
                h.RefreshFlags = r.Bits(8);
                FrameSize(ref r, h);
                RenderSize(ref r);
            }
            else
            {
                h.BitDepth = state.BitDepth;
                h.RefreshFlags = r.Bits(8);
                for (var i = 0; i < 3; i++)
                    (h.RefIndex[i], h.SignBias[i]) = (r.Bits(3), r.Bit());

                // frame_size_with_refs: the first reference flagged lends its size.
                var found = false;
                for (var i = 0; i < 3 && !found; i++)
                {
                    if (r.Bit() == 1)
                        ((h.Width, h.Height), found) = (state.RefSizes[h.RefIndex[i]], true);
                }

                if (!found)
                    FrameSize(ref r, h);
                RenderSize(ref r);
                h.HighPrecisionMv = r.Bit() == 1;
                if (r.Bit() == 1)
                {
                    h.InterpFilter = 4;
                }
                else
                {
                    var literal = r.Bits(2);
                    h.InterpFilter = literal <= 1 ? literal ^ 1 : literal;
                }
            }
        }

        if (!h.ErrorResilient)
            (h.RefreshContext, h.ParallelMode) = (r.Bit() == 1, r.Bit() == 1);
        else
            (h.RefreshContext, h.ParallelMode) = (false, true);

        // The accelerator resets its probability contexts itself (reset_frame_context); intra frames name context 0, as FFmpeg's DXVA does.
        h.ContextIndex = r.Bits(2);
        if (h.FrameIsIntra || h.ErrorResilient)
            state.PastIndependence();
        if (h.FrameIsIntra)
            h.ContextIndex = 0;

        // loop_filter_params
        (h.FilterLevel, h.Sharpness) = (r.Bits(6), r.Bits(3));
        h.DeltaEnabled = r.Bit() == 1;
        if (h.DeltaEnabled)
        {
            h.DeltaUpdate = r.Bit() == 1;
            if (h.DeltaUpdate)
            {
                for (var i = 0; i < 4; i++)
                {
                    if (r.Bit() == 1)
                        state.RefDeltas[i] = r.Signed(6);
                }

                for (var i = 0; i < 2; i++)
                {
                    if (r.Bit() == 1)
                        state.ModeDeltas[i] = r.Signed(6);
                }
            }
        }

        // quantization_params
        h.BaseQ = r.Bits(8);
        (h.YDc, h.UvDc, h.UvAc) = (DeltaQ(ref r), DeltaQ(ref r), DeltaQ(ref r));

        // segmentation_params (tree / prediction probabilities and feature data persist until updated)
        h.SegEnabled = r.Bit() == 1;
        if (h.SegEnabled)
        {
            h.SegUpdateMap = r.Bit() == 1;
            if (h.SegUpdateMap)
            {
                for (var i = 0; i < 7; i++)
                    state.TreeProbs[i] = Prob(ref r);
                h.SegTemporal = r.Bit() == 1;
                for (var i = 0; i < 3; i++)
                    state.PredProbs[i] = h.SegTemporal ? Prob(ref r) : (byte)255;
            }

            if (r.Bit() == 1)
            {
                state.SegAbsDelta = r.Bit() == 1;
                for (var i = 0; i < 8; i++)
                {
                    for (var j = 0; j < 4; j++)
                    {
                        var value = 0;
                        state.FeatureEnabled[i, j] = r.Bit() == 1;
                        if (state.FeatureEnabled[i, j])
                        {
                            value = r.Bits(FeatureBits[j]);
                            if (FeatureSigned[j] && r.Bit() == 1)
                                value = -value;
                        }

                        state.FeatureData[i, j] = value;
                    }
                }
            }
        }

        // tile_info
        var sb64Cols = (((h.Width + 7) >> 3) + 7) >> 3;
        var minLog2 = 0;
        while ((64 << minLog2) < sb64Cols)
            minLog2++;
        var maxLog2 = 1;
        while ((sb64Cols >> maxLog2) >= 4)
            maxLog2++;
        maxLog2--;
        h.TileColsLog2 = minLog2;
        while (h.TileColsLog2 < maxLog2 && r.Bit() == 1)
            h.TileColsLog2++;
        h.TileRowsLog2 = r.Bit();
        if (h.TileRowsLog2 == 1)
            h.TileRowsLog2 += r.Bit();

        h.CompressedSize = r.Bits(16);
        h.UncompressedSize = (r.Position + 7) >> 3;
        if (r.Overrun || h.Width <= 0 || h.Height <= 0 || h.CompressedSize == 0 || h.UncompressedSize + h.CompressedSize > frame.Length)
            return null;
        if (h.FrameIsIntra)
            state.BitDepth = h.BitDepth;
        return h;
    }

    private static bool SyncCode(ref Vp9Bits r) => r.Bits(8) == 0x49 && r.Bits(8) == 0x83 && r.Bits(8) == 0x42;

    // color_config for Profiles 0 and 2 (4:2:0 only: subsampling is implied).
    private static bool ColorConfig(ref Vp9Bits r, Vp9Header h, out string? unsupported)
    {
        unsupported = null;
        h.BitDepth = h.Profile >= 2 ? r.Bit() == 1 ? 12 : 10 : 8;
        if (r.Bits(3) == 7)
        {
            unsupported = "VP9 RGB";
            return false;
        }

        r.Bit(); // color_range
        if (h.BitDepth != 12)
            return true;
        unsupported = "12-bit VP9";
        return false;
    }

    private static void FrameSize(ref Vp9Bits r, Vp9Header h) => (h.Width, h.Height) = (r.Bits(16) + 1, r.Bits(16) + 1);

    private static void RenderSize(ref Vp9Bits r)
    {
        if (r.Bit() == 1)
            r.Bits(32);
    }

    private static int DeltaQ(ref Vp9Bits r) => r.Bit() == 1 ? r.Signed(4) : 0;

    private static byte Prob(ref Vp9Bits r) => r.Bit() == 1 ? (byte)r.Bits(8) : (byte)255;
}

/// <summary>What a VP9 stream carries from frame to frame (decode order), reset by a seek.</summary>
internal sealed class Vp9State
{
    public readonly int[] RefDeltas = [1, 0, -1, -1];
    public readonly int[] ModeDeltas = new int[2];
    public bool SegAbsDelta;
    public readonly byte[] TreeProbs = [255, 255, 255, 255, 255, 255, 255];
    public readonly byte[] PredProbs = [255, 255, 255];
    public readonly bool[,] FeatureEnabled = new bool[8, 4];
    public readonly int[,] FeatureData = new int[8, 4];

    /// <summary>The frame size of each of the eight reference slots (frame_size_with_refs, ref_frame_coded_width / height).</summary>
    public readonly (int Width, int Height)[] RefSizes = new (int, int)[8];

    /// <summary>The bit depth of the last intra frame (inter frames inherit it).</summary>
    public int BitDepth = 8;

    /// <summary>The last decoded frame (not a shown existing one): its size and whether it was shown (use_prev_in_find_mv_refs).</summary>
    public int LastWidth, LastHeight;
    public bool LastShowFrame, HaveLast;

    /// <summary>setup_past_independence: loop filter deltas and segmentation features back to their defaults.</summary>
    public void PastIndependence()
    {
        (RefDeltas[0], RefDeltas[1], RefDeltas[2], RefDeltas[3]) = (1, 0, -1, -1);
        (ModeDeltas[0], ModeDeltas[1]) = (0, 0);
        Array.Clear(FeatureEnabled);
        Array.Clear(FeatureData);
        SegAbsDelta = false;
    }

    /// <summary>A seek: everything forgotten (the next frame decoded is a key frame).</summary>
    public void Reset()
    {
        PastIndependence();
        Array.Fill(TreeProbs, (byte)255);
        Array.Fill(PredProbs, (byte)255);
        Array.Clear(RefSizes);
        (BitDepth, LastWidth, LastHeight, LastShowFrame, HaveLast) = (8, 0, 0, false, false);
    }
}
