namespace HandPegApp.Compositor.AiBridge;

// ----- Pass 6.0.4: the VodEmbed job's tensor contract (shared by HandPeg.AiWorker.exe's VodChapterHandler and the goldens) -----
//
// MobileCLIP-S0's image processor: the shortest edge resized to 256 (bilinear), a centre crop to 256 x 256, RGB rescaled to 0-1 with no
// mean/std normalization, planar CHW. Its image_embeds (512) come back L2-normalized so the editor compares them by dot product.

/// <summary>Preprocessing and output shape of the VodEmbed job (AiJobKind.VodEmbed).</summary>
internal static class VodEmbedding
{
    /// <summary>The model's square input side and its embedding length.</summary>
    public const int Side = 256, Dimensions = 512;

    /// <summary>Floats of one preprocessed frame (3 x Side x Side).</summary>
    public const int FrameFloats = 3 * Side * Side;

    /// <summary>
    /// Writes one BGRA frame (<paramref name="width"/> x <paramref name="height"/>, tightly packed) into <paramref name="chw"/> as the model's
    /// planar RGB input: shortest edge to <see cref="Side"/> by bilinear sampling, centre-cropped, 0-1. Pure.
    /// </summary>
    public static void Preprocess(ReadOnlySpan<byte> bgra, int width, int height, Span<float> chw)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4 || chw.Length < FrameFloats)
            throw new ArgumentException("A VOD frame is BGRA width x height and its tensor 3 x 256 x 256.");

        // The scale that brings the shortest edge to Side; the crop window is centred in the scaled picture.
        var scale = (double)Side / Math.Min(width, height);
        var (scaledWidth, scaledHeight) = (width * scale, height * scale);
        var (left, top) = ((scaledWidth - Side) / 2, (scaledHeight - Side) / 2);
        const int Plane = Side * Side;
        const float Unit = 1f / 255f;
        for (var y = 0; y < Side; y++)
        {
            var sy = Math.Clamp((y + top + 0.5) / scale - 0.5, 0, height - 1);
            var y0 = (int)sy;
            var y1 = Math.Min(y0 + 1, height - 1);
            var fy = (float)(sy - y0);
            for (var x = 0; x < Side; x++)
            {
                var sx = Math.Clamp((x + left + 0.5) / scale - 0.5, 0, width - 1);
                var x0 = (int)sx;
                var x1 = Math.Min(x0 + 1, width - 1);
                var fx = (float)(sx - x0);
                var at = y * Side + x;
                for (var c = 0; c < 3; c++)
                {
                    // BGRA byte c is blue for 0: plane 2 - c is RGB order.
                    var top0 = bgra[(y0 * width + x0) * 4 + c] + (bgra[(y0 * width + x1) * 4 + c] - bgra[(y0 * width + x0) * 4 + c]) * fx;
                    var bottom = bgra[(y1 * width + x0) * 4 + c] + (bgra[(y1 * width + x1) * 4 + c] - bgra[(y1 * width + x0) * 4 + c]) * fx;
                    chw[(2 - c) * Plane + at] = (top0 + (bottom - top0) * fy) * Unit;
                }
            }
        }
    }

    /// <summary>Scales <paramref name="vector"/> to unit length in place (left as it is when it is all zero or not finite).</summary>
    public static void Normalize(Span<float> vector)
    {
        double sum = 0;
        foreach (var v in vector)
            sum += (double)v * v;
        if (!(sum > 1e-20) || !double.IsFinite(sum))
            return;
        var inverse = (float)(1 / Math.Sqrt(sum));
        for (var i = 0; i < vector.Length; i++)
            vector[i] *= inverse;
    }

    /// <summary>Bytes of one BGRA frame in the payload; the job's frame count fits <see cref="AiControlLayout.VodFramesPerJob"/> and the window.</summary>
    public static int FrameBytes(int width, int height) => width * height * 4;

    /// <summary>True when <paramref name="frames"/> frames of <paramref name="width"/> x <paramref name="height"/> make a valid VodEmbed job.</summary>
    public static bool Fits(int frames, int width, int height) =>
        frames is > 0 and <= AiControlLayout.VodFramesPerJob && width is > 0 and <= 1920 && height is > 0 and <= 1080
        && (long)frames * FrameBytes(width, height) <= AiControlLayout.PayloadWindowBytes
        && (long)frames * Dimensions * sizeof(float) <= AiControlLayout.PayloadWindowBytes;
}
