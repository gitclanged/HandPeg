// ----- FlexiGlass: the optical active-word caption pill (Pass 6.0B3; supersedes LiquidGlass.hlsl's CSLiquidGlass) -----
//
// CSFlexiGlass draws one glass pill over the composited frame in linear light: a rounded-pill signed-distance field gives the shape and
// its analytical normal. The body is a convex dome that shows the backdrop magnified by 1 + Shape.w about the pill's centre; towards the
// edge a curved quarter-circle rim bends the view ray by Snell's law (one index per colour channel: chromatic dispersion), so the backdrop
// warps along the rim instead of being ringed by a hard outline. The bent rays read the backdrop through the linear-FP16 SPD mip pyramid
// (the frost). A soft Schlick rim, brightest on the side facing the light, a Blinn-Phong lobe and a feathered catchlight across the upper
// dome light the glass; a soft contact shadow dropped below the pill makes it float. The body tint darkens over a bright backdrop and
// lightens over a dark one (legibility). The math is mirrored line for line by LiquidGlassOptics.cs (the CPU reference the goldens compare
// against); change both together.
//
// Bindings: b0 LiquidGlassConstants (root CBV), b1 HpDraw: Input the backdrop (RGBA16F linear, premultiplied, mip 0), Aux the SPD pyramid's
// all-levels SRV (level k = mip k + 1 of the backdrop; HP_NULL_TEXTURE2D for none), Output the frame's UAV (already holding the backdrop:
// only the pill's region is written), Width / Height the frame, Mip the pyramid's level count. The dispatch covers Region only.

#include "Bindless.hlsli"

cbuffer LiquidGlassConstants : register(b0)
{
    float4 Pill;      // centre x, y, half width, half height (output pixels)
    float4 Shape;     // corner radius, lens depth, anti-aliasing width, dome magnification (0.04 to 0.08)
    float4 Stretch;   // the squash and stretch axis x, y, the scale along it, the scale across it
    float4 Optics;    // refractive index, dispersion (index spread about green), frost (backdrop level: 0 sharp), rim light
    float4 Light;     // specular, the light's unit direction x, y, z (screen y down)
    float4 Tint;      // linear rgb, strength
    float4 Misc;      // luma adapt (0 when off), opacity, catchlight, contact shadow
    uint4 Region;     // the dispatch's first pixel x, y and its size in pixels
};

static const float GlassThicknessFloor = 0.35;  // the lens's least thickness, a fraction of the lens depth
static const float GlassSpecularPower = 40;     // the Blinn-Phong exponent
static const float GlassLumaLevel = 5;          // the backdrop level the adaptive tint averages
static const float GlassDomeTilt = 4;           // the dome's slope at its edge per unit of magnification (shading only)
static const float GlassRimFloor = 0.25;        // the rim light on the side facing away from the light
static const float GlassCatchRow = -0.58;       // the catchlight band's centre, a fraction of the half height (above the centre)
static const float GlassCatchWidth = 0.26;      // and its half width
static const float GlassShadowDrop = 0.22;      // the contact shadow's drop below the pill, a fraction of the half height
static const float GlassShadowSoft = 0.55;      // and its feather either side of the pill's outline

float4 GlassBackdrop(float2 uv, float frost)
{
    float4 sharp = HpTexture(HpDraw.Input).SampleLevel(HpLinearClamp, uv, 0);
    if (frost <= 0 || HpDraw.Mip == 0)
        return sharp;
    float4 soft = HpTexture(HpDraw.Aux).SampleLevel(HpLinearClamp, uv, max(frost - 1, 0));
    return frost < 1 ? lerp(sharp, soft, frost) : soft;
}

float3 GlassRefract(float3 i, float3 n, float eta)
{
    float cosi = -dot(i, n);
    float k = 1 - eta * eta * (1 - cosi * cosi);
    return eta * i + (eta * cosi - sqrt(max(k, 0))) * n;
}

// The backdrop position (output pixels) one channel's refracted ray lands on.
float2 GlassLanding(float2 p, float3 n, float eta, float thickness)
{
    float3 t = GlassRefract(float3(0, 0, -1), n, 1 / max(eta, 1));
    return p + t.xy / max(-t.z, 0.2) * thickness;
}

// An offset from the pill's centre in the pill's own frame: scaled along and across the squash and stretch axis.
float2 GlassFrame(float2 d)
{
    float2 along = Stretch.xy;
    float2 across = float2(-along.y, along.x);
    return dot(d, along) / Stretch.z * along + dot(d, across) / Stretch.w * across;
}

// The rounded pill's signed distance (negative inside) at q in its own frame.
float GlassDistance(float2 q)
{
    float2 a = abs(q) - Pill.zw + Shape.x;
    return length(max(a, 0)) + min(max(a.x, a.y), 0) - Shape.x;
}

[numthreads(8, 8, 1)]
void CSFlexiGlass(uint3 id : SV_DispatchThreadID)
{
    uint2 pixel = Region.xy + id.xy;
    if (id.x >= Region.z || id.y >= Region.w || pixel.x >= HpDraw.Width || pixel.y >= HpDraw.Height)
        return;

    float2 size = float2(HpDraw.Width, HpDraw.Height);
    float2 p = pixel + 0.5;
    float4 here = HpTexture(HpDraw.Input).Load(int3(pixel, 0));

    // The pill's signed distance and its outward gradient, in the squashed and stretched frame.
    float2 q = GlassFrame(p - Pill.xy);
    float radius = Shape.x;
    float2 a = abs(q) - Pill.zw + radius;
    float2 outer = max(a, 0);
    float dist = length(outer) + min(max(a.x, a.y), 0) - radius;
    float2 g = outer.x > 0 || outer.y > 0 ? outer : (a.x > a.y ? float2(1, 0) : float2(0, 1));
    g *= float2(q.x < 0 ? -1 : 1, q.y < 0 ? -1 : 1);
    g = GlassFrame(g);
    g = g / max(length(g), 1e-6);

    float coverage = saturate(0.5 - dist / Shape.z) * Misc.y;

    // The floating contact shadow: the pill's outline dropped below it and feathered, darkening the frame round the glass.
    float soft = GlassShadowSoft * Pill.w;
    float shadow = Misc.w * Misc.y * (1 - smoothstep(-soft, soft, GlassDistance(GlassFrame(p - Pill.xy - float2(0, GlassShadowDrop * Pill.w)))));
    if (coverage <= 0 && shadow <= 0)
        return;
    float4 under = float4(here.rgb * (1 - shadow), lerp(here.a, 1, shadow));
    if (coverage <= 0)
    {
        HpRwTexture(HpDraw.Output)[pixel] = under;
        return;
    }

    // The curved rim: a quarter circle of radius LensDepth round the dome. Its slope bends the rays by Snell's law, most at the edge.
    float depth = max(Shape.y, 1e-3);
    float k = min(saturate(1 + min(dist, 0) / depth), 0.985);
    float lift = sqrt(1 - k * k);
    float2 slope = g * (k / lift);
    float3 rim = normalize(float3(slope, 1));
    float thickness = depth * max(lift, GlassThicknessFloor);

    // The convex dome: the backdrop magnified about the centre; its gentle tilt (with the rim's) shapes the light.
    float2 u = (p - Pill.xy) / Pill.zw;
    float2 lens = Pill.xy + (p - Pill.xy) / (1 + Shape.w);
    float3 n = normalize(float3(slope + u * (Shape.w * GlassDomeTilt), 1));

    float2 inverse = 1 / size;
    float frost = Optics.z;
    float r = GlassBackdrop(GlassLanding(lens, rim, Optics.x - Optics.y, thickness) * inverse, frost).r;
    float4 green = GlassBackdrop(GlassLanding(lens, rim, Optics.x, thickness) * inverse, frost);
    float b = GlassBackdrop(GlassLanding(lens, rim, Optics.x + Optics.y, thickness) * inverse, frost).b;
    float3 seen = float3(r, green.g, b);

    // Backdrop-luma adaptive tint: the local average under the pill, from a coarse level of the pyramid.
    float luma = dot(GlassBackdrop(Pill.xy * inverse, GlassLumaLevel).rgb, float3(0.2126, 0.7152, 0.0722));
    float gain = lerp(1, clamp(0.3 / max(luma, 1e-3), 0.45, 1.8), Misc.x);
    float3 body = lerp(seen, Tint.rgb, Tint.a) * gain;

    // The soft rim (Schlick Fresnel, brightest facing the light: no hard outline), the top-lit specular, and the catchlight band
    // across the upper dome, faded towards the caps and the rim.
    float f0 = (Optics.x - 1) / (Optics.x + 1);
    f0 *= f0;
    float fresnel = f0 + (1 - f0) * pow(1 - saturate(n.z), 5);
    float facing = saturate(dot(g, Light.yz) * 0.5 + 0.5);
    float3 h = normalize(Light.yzw + float3(0, 0, 1));
    float band = saturate(1 - abs(u.y - GlassCatchRow) / GlassCatchWidth);
    float catchlight = Misc.z * band * band * (3 - 2 * band) * saturate(1 - u.x * u.x) * saturate(-dist / depth);
    float shine = Optics.w * fresnel * lerp(GlassRimFloor, 1, facing) + Light.x * pow(saturate(dot(n, h)), GlassSpecularPower) + catchlight;

    float3 glass = body + shine;
    HpRwTexture(HpDraw.Output)[pixel] = float4(lerp(under.rgb, glass, coverage), lerp(under.a, 1, coverage));
}
