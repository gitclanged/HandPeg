using System.Numerics;
using Float4 = System.Numerics.Vector4;
using HandPegApp.Compositor.Dx12;

namespace HandPegApp.Compositor.Dxr;

/// <summary>
/// Sub-triangle Opacity Micromaps from a plane's alpha (Pass 6.0A, lane L4; DXR 1.2). Each of a plane's two triangles gets one 4-state
/// OMM (OC1_4_STATE) at a subdivision level that keeps a micro-triangle within about <see cref="TexelsAcross"/> texels: a micro-triangle
/// whose every reachable texel (one texel of slack round it) is solid is OPAQUE, every one clear TRANSPARENT, else UNKNOWN_OPAQUE, which
/// the any-hit shader settles. So the hardware skips any-hit on all but the edges of a cutout, text or HUD matte, and the result is
/// exactly the alpha test's. Micro-triangles follow the specification's bird curve (<see cref="MicroTriangle"/>, <see cref="IndexOf"/>).
/// Baked on the GPU (DxrOmm.hlsl CSDxrBakeOmm); <see cref="BakeCpu"/> is the same bake word for word, the goldens' reference.
/// </summary>
internal static class DxrOmmBaker
{
    public const int MinLevel = 2, MaxLevel = 7, TexelsAcross = 32;

    /// <summary>The subdivision level for a texture of <paramref name="width"/> x <paramref name="height"/> texels.</summary>
    public static int LevelFor(int width, int height)
    {
        var across = Math.Max(Math.Max(width, height), 1) / (double)TexelsAcross;
        return Math.Clamp((int)Math.Ceiling(Math.Log2(Math.Max(across, 1))), MinLevel, MaxLevel);
    }

    /// <summary>Micro-triangles of one triangle at <paramref name="level"/> (4^level).</summary>
    public static int MicroTriangles(int level) => 1 << (2 * level);

    /// <summary>32-bit words of one triangle's 4-state OMM (16 micro-triangles a word).</summary>
    public static int WordsPerTriangle(int level) => Math.Max(MicroTriangles(level) / 16, 1);

    // ----- The bird curve (D3D12 / Vulkan micromap specification reference code) -----

    private static uint EvenBits(uint x)
    {
        x &= 0x55555555u;
        x = (x | (x >> 1)) & 0x33333333u;
        x = (x | (x >> 2)) & 0x0f0f0f0fu;
        x = (x | (x >> 4)) & 0x00ff00ffu;
        x = (x | (x >> 8)) & 0x0000ffffu;
        return x;
    }

    private static uint PrefixEor(uint x)
    {
        x ^= x >> 1;
        x ^= x >> 2;
        x ^= x >> 4;
        x ^= x >> 8;
        return x;
    }

    // A prefix XOR of each 16-bit lane on its own (the reference's prefixEor2): only the low lane reaches the index.
    private static uint PrefixEor2(uint x)
    {
        x ^= (x >> 1) & 0x7fff7fffu;
        x ^= (x >> 2) & 0x3fff3fffu;
        x ^= (x >> 4) & 0x0fff0fffu;
        x ^= (x >> 8) & 0x00ff00ffu;
        return x;
    }

    private static uint Spread(uint x)
    {
        x = (x | (x << 8)) & 0x00ff00ffu;
        x = (x | (x << 4)) & 0x0f0f0f0fu;
        x = (x | (x << 2)) & 0x33333333u;
        x = (x | (x << 1)) & 0x55555555u;
        return x;
    }

    /// <summary>Micro-triangle <paramref name="index"/>'s barycentric vertices (u weighs vertex 1, v vertex 2); DxrScene.hlsli DxrMicroTriangle.</summary>
    public static (Vector2 B0, Vector2 B1, Vector2 B2) MicroTriangle(uint index, int level)
    {
        if (level == 0)
            return (new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1));
        var e0 = EvenBits(index);
        var e1 = EvenBits(index >> 1);
        var fx = PrefixEor(e0);
        var fy = PrefixEor(e0 & ~e1);
        var t = fy ^ e1;
        var mask = (1u << level) - 1;
        var iu = ((fx & ~t) | (e0 & ~t) | (~e0 & ~fx & t)) & mask;
        var iv = (fy ^ e0) & mask;
        var iw = ((~fx & ~t) | (e0 & ~t) | (~e0 & fx & t)) & mask;
        var upright = ((iu ^ iv ^ iw) & 1) != 0;
        if (!upright)
        {
            iu++;
            iv++;
        }

        var step = 1f / (1u << level);
        var du = upright ? step : -step;
        var at = new Vector2(iu, iv) * step;
        return (at, at + new Vector2(du, 0), at + new Vector2(0, du));
    }

    /// <summary>The micro-triangle holding barycentric (<paramref name="u"/>, <paramref name="v"/>) at <paramref name="level"/>.</summary>
    public static uint IndexOf(float u, float v, int level)
    {
        float n = 1u << level;
        var iu = (uint)Math.Min(n * u, n - 1);
        var iv = (uint)Math.Min(n * v, n - 1);
        var iw = (uint)Math.Min(n * (1 - u - v), n - 1);
        var coordMask = (1u << level) - 1;
        var b0 = ~(iu ^ iw) & coordMask;
        var t = (iu ^ iv) & b0;
        var c = (((iu & iv & iw) | (~iu & ~iv & ~iw)) & coordMask) << 16;
        var f = PrefixEor2(t | c) ^ iu;
        var b1 = ((f & ~b0) | t) & coordMask;
        return Spread(b0) | (Spread(b1) << 1);
    }

    // ----- The bake -----

    /// <summary>The 4-state of micro-triangle <paramref name="index"/> of triangle <paramref name="triangle"/>; DxrScene.hlsli DxrMicroState.</summary>
    public static uint MicroState(ReadOnlySpan<float> alpha, int width, int height, int triangle, uint index, int level, float opacity, float cut)
    {
        var (b0, b1, b2) = MicroTriangle(index, level);
        var u0 = triangle == 0 ? b0 : Vector2.One - b0;
        var u1 = triangle == 0 ? b1 : Vector2.One - b1;
        var u2 = triangle == 0 ? b2 : Vector2.One - b2;
        var size = new Vector2(width, height);
        var lo = Vector2.Min(u0, Vector2.Min(u1, u2)) * size;
        var hi = Vector2.Max(u0, Vector2.Max(u1, u2)) * size;
        var (x0, y0) = (Math.Clamp((int)MathF.Floor(lo.X) - 1, 0, width - 1), Math.Clamp((int)MathF.Floor(lo.Y) - 1, 0, height - 1));
        var (x1, y1) = (Math.Clamp((int)MathF.Floor(hi.X) + 1, 0, width - 1), Math.Clamp((int)MathF.Floor(hi.Y) + 1, 0, height - 1));
        bool solid = false, clear = false;
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var on = alpha[y * width + x] * opacity >= cut;
                solid |= on;
                clear |= !on;
            }
        }

        return solid && clear ? DxrApi.OmmUnknownOpaque : solid ? DxrApi.OmmOpaque : DxrApi.OmmTransparent;
    }

    /// <summary>
    /// Both triangles' OMM data (triangle 0's words, then triangle 1's) from straight alpha, <paramref name="width"/> x
    /// <paramref name="height"/>, as the GPU bakes it.
    /// </summary>
    public static uint[] BakeCpu(ReadOnlySpan<float> alpha, int width, int height, int level, float opacity, float cut)
    {
        var words = WordsPerTriangle(level);
        var data = new uint[2 * words];
        var count = MicroTriangles(level);
        for (var triangle = 0; triangle < 2; triangle++)
        {
            for (var i = 0; i < count; i++)
                data[triangle * words + i / 16] |= MicroState(alpha, width, height, triangle, (uint)i, level, opacity, cut) << (2 * (i % 16));
        }

        return data;
    }

    /// <summary>The 4-state of micro-triangle <paramref name="index"/> of <paramref name="triangle"/> in baked data.</summary>
    public static uint StateIn(ReadOnlySpan<uint> data, int level, int triangle, uint index) =>
        (data[triangle * WordsPerTriangle(level) + (int)(index / 16)] >> (int)(2 * (index % 16))) & 3;

    /// <summary>
    /// Records the GPU bake of the plane whose alpha is <paramref name="alphaSrv"/> into the raw UAV <paramref name="dataUav"/> (at least
    /// 8 x <see cref="WordsPerTriangle"/> bytes, in UnorderedAccess). False on a device without the build's bindless DXIL.
    /// </summary>
    public static bool BakeGpu(Dx12Device gpu, Dx12CommandList list, uint alphaSrv, int width, int height, int level, float opacity, float cut, uint dataUav)
    {
        if (!Dx12Passes.Supported(gpu) || !DxilLibrary.Has(DxrTiers.OmmBaker))
            return false;
        var words = WordsPerTriangle(level);
        var draw = Dx12DrawIndices.Of(alphaSrv, dataUav, width, height);
        draw.Flags = (uint)level;
        draw.Mip = (uint)words;
        draw.Values = new Float4(opacity, cut, 0, 0);
        Dx12Passes.Dispatch(gpu, list, DxrTiers.OmmBaker, draw, 0, (uint)((2 * words + 63) / 64), 1);
        return true;
    }

    /// <summary>The share of micro-triangles the hardware settles without any-hit (OPAQUE or TRANSPARENT).</summary>
    public static double KnownShare(ReadOnlySpan<uint> data, int level)
    {
        var count = MicroTriangles(level);
        var known = 0;
        for (var triangle = 0; triangle < 2; triangle++)
        {
            for (var i = 0u; i < count; i++)
                known += StateIn(data, level, triangle, i) is DxrApi.OmmOpaque or DxrApi.OmmTransparent ? 1 : 0;
        }

        return known / (2.0 * count);
    }
}
