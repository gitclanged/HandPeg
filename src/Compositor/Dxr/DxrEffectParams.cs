using System.Numerics;
using HandPegApp.Models.Effects;

namespace HandPegApp.Compositor.Dxr;

/// <summary>
/// A raytraced card's packets (EffectRegistry.Dxr: RaytracedSlot, its kind in the first packet's last lane) back into a
/// <see cref="DxrEffect"/> and the clip's lift, in the canvas's pixels. The lanes follow the card's parameters in order; percentages
/// arrive as 0-1 (GpuScale) except the light's position and height, which stay in % of the picture.
/// </summary>
internal static class DxrEffectParams
{
    /// <summary>Packets of a card of <paramref name="kind"/> (Volumetric Light's colour and rays spill into a second).</summary>
    public static int PacketsOf(DxrEffectKind kind) => kind == DxrEffectKind.Volume ? 2 : 1;

    /// <summary>True for a raytraced card's first packet; its kind is then in <paramref name="kind"/>.</summary>
    public static bool IsCard(in GpuEffectPacket first, out DxrEffectKind kind)
    {
        kind = DxrEffectKind.Shadow;
        if (first.Slot != EffectRegistry.RaytracedSlot)
            return false;
        var variant = (int)MathF.Round(first.P7);
        if (variant is < 0 or > 3)
            return false;
        kind = (DxrEffectKind)variant;
        return true;
    }

    private static float Lane(in GpuEffectPacket packet, int lane) => lane switch
    {
        0 => packet.P0,
        1 => packet.P1,
        2 => packet.P2,
        3 => packet.P3,
        4 => packet.P4,
        5 => packet.P5,
        6 => packet.P6,
        _ => packet.P7,
    };

    private static float SrgbToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

    /// <summary>
    /// The effect of a card on scene plane <paramref name="plane"/> of a <paramref name="width"/> x <paramref name="height"/> canvas, and
    /// how far the card lifts its clip off the picture (the host places the plane with it: DxrPlaneMath.Layer). False when the packets
    /// are not a whole raytraced card.
    /// </summary>
    public static bool Read(ReadOnlySpan<GpuEffectPacket> packets, int plane, int width, int height, out DxrEffect effect, out float lift)
    {
        effect = new DxrEffect();
        lift = 0;
        if (packets.Length == 0 || !IsCard(packets[0], out var kind) || packets.Length < PacketsOf(kind))
            return false;
        var p = packets[0];
        float W = width, H = height;
        switch (kind)
        {
            case DxrEffectKind.Shadow:
                lift = p.P1;
                effect = new DxrEffect
                {
                    Kind = kind,
                    Plane = plane,
                    Strength = Math.Clamp(p.P0, 0, 1),
                    Light = new Vector3(p.P2 / 100 * W, p.P3 / 100 * H, -MathF.Max(p.P4, 1) / 100 * H),
                    LightRadius = MathF.Max(p.P5, 0) / 100 * H,
                    Samples = (int)MathF.Round(p.P6),
                };
                return true;
            case DxrEffectKind.Reflect:
                lift = p.P3;
                effect = new DxrEffect
                {
                    Kind = kind,
                    Plane = plane,
                    Strength = Math.Clamp(p.P0, 0, 1),
                    Roughness = Math.Clamp(p.P1, 0, 1),
                    Fresnel = Math.Clamp(p.P2, 0, 1),
                    Samples = (int)MathF.Round(p.P4),
                };
                return true;
            case DxrEffectKind.Refract:
                lift = p.P4;
                effect = new DxrEffect
                {
                    Kind = kind,
                    Plane = plane,
                    IorOrDensity = Math.Clamp(p.P0, 1, 2.5f),
                    ThicknessOrDepth = MathF.Max(p.P1, 0),
                    Roughness = Math.Clamp(p.P2, 0, 1),
                    PictureMix = Math.Clamp(p.P3, 0, 1),
                    Samples = (int)MathF.Round(p.P5),
                };
                return true;
            default:
                var q = packets[1];
                lift = MathF.Max(p.P4, 0);
                effect = new DxrEffect
                {
                    Kind = kind,
                    Plane = plane,
                    Strength = MathF.Max(p.P0, 0),
                    Light = new Vector3(p.P1 / 100 * W, p.P2 / 100 * H, -lift * Math.Clamp(p.P3, 0, 1)),
                    IorOrDensity = Math.Clamp(p.P5, 0, 1),
                    // The medium reaches as far in front of the clip as the clip is lifted: samples in front of the caster see the light
                    // (behind it, Light.Z) through its matte, so an opaque and a perforated cutout cast different shafts.
                    ThicknessOrDepth = MathF.Max(2 * lift, 1),
                    Anisotropy = Math.Clamp(p.P6, -0.9f, 0.9f),
                    LightColor = new Vector3(SrgbToLinear(Lane(q, 0)), SrgbToLinear(Lane(q, 1)), SrgbToLinear(Lane(q, 2))),
                    Falloff = MathF.Max(W, H),
                    Samples = (int)MathF.Round(Lane(q, 3)),
                };
                return true;
        }
    }
}
