using System.Runtime.InteropServices;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Services;
using Float4 = System.Numerics.Vector4;

namespace HandPegApp.Compositor.LiquidGlass;

/// <summary>LiquidGlassConstants (LiquidGlass.hlsl, b0): seven float4 registers and the dispatch region, 128 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct LiquidGlassConstants
{
    public Float4 Pill, Shape, Stretch, Optics, Light, Tint, Misc;
    public uint RegionX, RegionY, RegionWidth, RegionHeight;
}

/// <summary>
/// The Liquid Glass pill's optics (Pass 6.0A): the host of LiquidGlass.hlsl CSLiquidGlass on the D3D12 compositor and its CPU reference
/// (<see cref="Shade"/>, mirrored line for line), used by the goldens to hold the kernel to the math. The scene extension
/// (<see cref="GpuLayerExtension"/>, canvas pixels) becomes the kernel's constants at the frame's output scale, so the preview at any size
/// and GpuExport at the canvas size draw the same pill.
/// </summary>
internal static class LiquidGlassOptics
{
    public const string Entry = "CSLiquidGlass";

    /// <summary>The largest squash and stretch (at about 4000 canvas pixels per second), the specular exponent and the tint's backdrop level.</summary>
    public const float MostStretch = 0.18f, StretchSpeed = 4000, SpecularPower = 40, LumaLevel = 5;

    /// <summary>The index spread about green at full dispersion.</summary>
    public const float DispersionSpread = 0.04f;

    /// <summary>
    /// The kernel's constants for <paramref name="glass"/> on a <paramref name="width"/> x <paramref name="height"/> output that shows the
    /// canvas at <paramref name="scale"/> output pixels per canvas pixel, its origin at (<paramref name="offsetX"/>, <paramref name="offsetY"/>).
    /// </summary>
    public static LiquidGlassConstants Constants(in GpuLayerExtension glass, int width, int height, float scale = 1, float offsetX = 0, float offsetY = 0)
    {
        scale = float.IsFinite(scale) && scale > 0 ? scale : 1;
        var halfWidth = Math.Max(glass.PillHalfWidth * scale, 0.5f);
        var halfHeight = Math.Max(glass.PillHalfHeight * scale, 0.5f);
        var radius = Math.Clamp(glass.PillCornerRadius * scale, 0, Math.Min(halfWidth, halfHeight));

        // Squash and stretch along the velocity (area kept: along x (1 + s), across / (1 + s)).
        var (vx, vy) = (glass.PillVelocityX, glass.PillVelocityY);
        var speed = MathF.Sqrt(vx * vx + vy * vy);
        var stretch = (glass.GlassFlags & GpuLayerExtension.GlassFlagStretch) != 0 && speed > 1e-3f && float.IsFinite(speed)
            ? Math.Min(speed / StretchSpeed, 1) * MostStretch : 0;
        var (dx, dy) = stretch > 0 ? (vx / speed, vy / speed) : (1f, 0f);

        var eta = Math.Clamp(float.IsFinite(glass.RefractiveIndex) ? glass.RefractiveIndex : 1, 1, 2.5f);
        var spread = (glass.GlassFlags & GpuLayerExtension.GlassFlagDispersion) != 0 ? Math.Clamp(glass.Dispersion, 0, 1) * DispersionSpread : 0;
        var (lx, ly, lz) = (MathF.Sin(glass.LightAngle), -MathF.Cos(glass.LightAngle), 0.9f);
        var light = MathF.Sqrt(lx * lx + ly * ly + lz * lz);
        var adapt = (glass.GlassFlags & GpuLayerExtension.GlassFlagAdaptiveTint) != 0 ? Math.Clamp(glass.LumaAdapt, 0, 1) : 0;

        var constants = new LiquidGlassConstants
        {
            Pill = new(offsetX + glass.PillCenterX * scale, offsetY + glass.PillCenterY * scale, halfWidth, halfHeight),
            Shape = new(radius, Math.Max(glass.LensDepth * scale, 1e-3f), 1, 0.35f),
            Stretch = new(dx, dy, 1 + stretch, 1 / (1 + stretch)),
            Optics = new(eta, spread, Math.Clamp(glass.FrostMip, 0, Dx12Passes.SpdMaxMips), Math.Clamp(glass.FresnelRim, 0, 1)),
            Light = new(Math.Clamp(glass.Specular, 0, 1), lx / light, ly / light, lz / light),
            Tint = new(Math.Max(glass.TintR, 0), Math.Max(glass.TintG, 0), Math.Max(glass.TintB, 0), Math.Clamp(glass.TintStrength, 0, 1)),
            Misc = new(adapt, Math.Clamp(glass.Opacity, 0, 1), SpecularPower, LumaLevel),
        };

        // The region: the pill's box grown by the stretch and the anti-aliasing fringe, clipped to the output.
        var reach = (1 + stretch) * MathF.Max(halfWidth, halfHeight) + 2;
        var x0 = (int)Math.Clamp(MathF.Floor(constants.Pill.X - reach), 0, width);
        var y0 = (int)Math.Clamp(MathF.Floor(constants.Pill.Y - reach), 0, height);
        var x1 = (int)Math.Clamp(MathF.Ceiling(constants.Pill.X + reach), 0, width);
        var y1 = (int)Math.Clamp(MathF.Ceiling(constants.Pill.Y + reach), 0, height);
        (constants.RegionX, constants.RegionY, constants.RegionWidth, constants.RegionHeight) = ((uint)x0, (uint)y0, (uint)Math.Max(x1 - x0, 0), (uint)Math.Max(y1 - y0, 0));
        return constants;
    }

    /// <summary>
    /// Draws the pill into <paramref name="output"/> (a UAV already holding the backdrop) from <paramref name="backdrop"/> (a readable SRV
    /// of the same frame, linear light) and its SPD pyramid (null: no frost). False on a device without the bindless DXIL, for a glass
    /// that is not a pill, or when the pill is off the frame.
    /// </summary>
    public static bool Draw(Dx12Device gpu, Dx12CommandList list, in GpuLayerExtension glass, uint backdrop, Dx12Pyramid? pyramid, uint output,
        int width, int height, float scale = 1, float offsetX = 0, float offsetY = 0)
    {
        if (!Dx12Passes.Supported(gpu) || glass.Kind != GpuLayerExtension.KindLiquidGlass || !(glass.Opacity > 0))
            return false;
        var constants = Constants(glass, width, height, scale, offsetX, offsetY);
        if (constants.RegionWidth == 0 || constants.RegionHeight == 0)
            return false;
        var draw = Dx12DrawIndices.Of(backdrop, output, width, height);
        var levels = pyramid is { Levels: > 0 } ? pyramid.Levels : 0;
        draw.Aux = levels > 0 ? pyramid!.AllSrv : Dx12Bindless.NullTexture2D;
        draw.Mip = (uint)levels;
        Dx12Passes.Dispatch(gpu, list, Entry, draw, gpu.Upload.Constants(constants).Gpu, (constants.RegionWidth + 7) / 8, (constants.RegionHeight + 7) / 8);
        return true;
    }

    // ----- The CPU reference (LiquidGlass.hlsl, line for line) -----

    /// <summary>A backdrop read: (x, y) in output pixels, the frost level (0 sharp) as GlassBackdrop samples it.</summary>
    public delegate Float4 Backdrop(float x, float y, float frost);

    /// <summary>The pixel (<paramref name="x"/>, <paramref name="y"/>) the kernel writes over <paramref name="here"/>; <paramref name="here"/> unchanged outside the pill.</summary>
    public static Float4 Shade(in LiquidGlassConstants c, int x, int y, Float4 here, Backdrop backdrop)
    {
        var (px, py) = (x + 0.5f, y + 0.5f);
        var (ax, ay) = (c.Stretch.X, c.Stretch.Y);
        var (cx, cy) = (-ay, ax);
        var (qx, qy) = (px - c.Pill.X, py - c.Pill.Y);
        var qa = (qx * ax + qy * ay) / c.Stretch.Z;
        var qc = (qx * cx + qy * cy) / c.Stretch.W;
        (qx, qy) = (qa * ax + qc * cx, qa * ay + qc * cy);

        var radius = c.Shape.X;
        var (ex, ey) = (MathF.Abs(qx) - c.Pill.Z + radius, MathF.Abs(qy) - c.Pill.W + radius);
        var (ox, oy) = (MathF.Max(ex, 0), MathF.Max(ey, 0));
        var dist = MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(ex, ey), 0) - radius;
        var (gx, gy) = ox > 0 || oy > 0 ? (ox, oy) : ex > ey ? (1f, 0f) : (0f, 1f);
        (gx, gy) = (qx < 0 ? -gx : gx, qy < 0 ? -gy : gy);
        var ga = (gx * ax + gy * ay) / c.Stretch.Z;
        var gc = (gx * cx + gy * cy) / c.Stretch.W;
        (gx, gy) = (ga * ax + gc * cx, ga * ay + gc * cy);
        var glength = MathF.Max(MathF.Sqrt(gx * gx + gy * gy), 1e-6f);
        (gx, gy) = (gx / glength, gy / glength);

        var coverage = Saturate(0.5f - dist / c.Shape.Z) * c.Misc.Y;
        if (coverage <= 0)
            return here;

        var depth = MathF.Max(c.Shape.Y, 1e-3f);
        var k = MathF.Min(Saturate(1 + MathF.Min(dist, 0) / depth), 0.985f);
        var lift = MathF.Sqrt(1 - k * k);
        var n = Normalize(gx * (k / lift), gy * (k / lift), 1);
        var thickness = depth * MathF.Max(lift, c.Shape.W);

        var frost = c.Optics.Z;
        var (rx, ry) = Landing(px, py, n, c.Optics.X - c.Optics.Y, thickness);
        var (mx, my) = Landing(px, py, n, c.Optics.X, thickness);
        var (bx, by) = Landing(px, py, n, c.Optics.X + c.Optics.Y, thickness);
        var green = backdrop(mx, my, frost);
        var seen = new Float4(backdrop(rx, ry, frost).X, green.Y, backdrop(bx, by, frost).Z, 0);

        var local = backdrop(c.Pill.X, c.Pill.Y, c.Misc.W);
        var luma = local.X * 0.2126f + local.Y * 0.7152f + local.Z * 0.0722f;
        var gain = Lerp(1, Math.Clamp(0.3f / MathF.Max(luma, 1e-3f), 0.45f, 1.8f), c.Misc.X);
        var body = new Float4(Lerp(seen.X, c.Tint.X, c.Tint.W), Lerp(seen.Y, c.Tint.Y, c.Tint.W), Lerp(seen.Z, c.Tint.Z, c.Tint.W), 0) * gain;

        var f0 = (c.Optics.X - 1) / (c.Optics.X + 1);
        f0 *= f0;
        var fresnel = f0 + (1 - f0) * MathF.Pow(1 - Saturate(n.Z), 5);
        var h = Normalize(c.Light.Y, c.Light.Z, c.Light.W + 1);
        var shine = c.Optics.W * fresnel + c.Light.X * MathF.Pow(Saturate(n.X * h.X + n.Y * h.Y + n.Z * h.Z), c.Misc.Z);

        return new Float4(Lerp(here.X, body.X + shine, coverage), Lerp(here.Y, body.Y + shine, coverage), Lerp(here.Z, body.Z + shine, coverage), Lerp(here.W, 1, coverage));
    }

    private static (float X, float Y) Landing(float px, float py, (float X, float Y, float Z) n, float eta, float thickness)
    {
        // refract((0, 0, -1), n, 1 / eta): cos i = n.z.
        var ratio = 1 / MathF.Max(eta, 1);
        var cosi = n.Z;
        var k = 1 - ratio * ratio * (1 - cosi * cosi);
        var scale = ratio * cosi - MathF.Sqrt(MathF.Max(k, 0));
        var (tx, ty, tz) = (scale * n.X, scale * n.Y, -ratio + scale * n.Z);
        var down = MathF.Max(-tz, 0.2f);
        return (px + tx / down * thickness, py + ty / down * thickness);
    }

    private static (float X, float Y, float Z) Normalize(float x, float y, float z)
    {
        var length = MathF.Sqrt(x * x + y * y + z * z);
        return (x / length, y / length, z / length);
    }

    private static float Saturate(float v) => Math.Clamp(v, 0, 1);

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
