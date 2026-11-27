// ----- Liquid Glass: the optical active-word caption pill (Pass 6.0A, lane L5) -----
//
// CSLiquidGlass draws one glass pill over the composited frame in linear light: a rounded-pill signed-distance field gives the shape and
// its analytical normal, a quarter-circle rim bevel bends the view ray by Snell's law (one index per colour channel: chromatic dispersion),
// the bent rays read the backdrop through the linear-FP16 SPD mip pyramid (the frost), a Schlick Fresnel term lights the rim and a
// Blinn-Phong lobe the top-lit bevel, and the body tint darkens over a bright backdrop and lightens over a dark one (legibility).
// The math is mirrored line for line by LiquidGlassOptics.cs (the CPU reference the goldens compare against); change both together.
//
// Bindings: b0 LiquidGlassConstants (root CBV), b1 HpDraw: Input the backdrop (RGBA16F linear, premultiplied, mip 0), Aux the SPD pyramid's
// all-levels SRV (level k = mip k + 1 of the backdrop; HP_NULL_TEXTURE2D for none), Output the frame's UAV (already holding the backdrop:
// only the pill's region is written), Width / Height the frame, Mip the pyramid's level count. The dispatch covers Region only.

#include "Bindless.hlsli"

cbuffer LiquidGlassConstants : register(b0)
{
    float4 Pill;      // centre x, y, half width, half height (output pixels)
    float4 Shape;     // corner radius, lens depth, anti-aliasing width, thickness floor (fraction of the lens depth)
    float4 Stretch;   // the velocity's unit direction x, y, the scale along it, the scale across it
    float4 Optics;    // refractive index, dispersion (index spread about green), frost (backdrop level: 0 sharp), Fresnel rim
    float4 Light;     // specular, the light's unit direction x, y, z (screen y down)
    float4 Tint;      // linear rgb, strength
    float4 Misc;      // luma adapt (0 when off), opacity, specular exponent, the backdrop level the adaptive tint averages
    uint4 Region;     // the dispatch's first pixel x, y and its size in pixels
};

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

[numthreads(8, 8, 1)]
void CSLiquidGlass(uint3 id : SV_DispatchThreadID)
{
    uint2 pixel = Region.xy + id.xy;
    if (id.x >= Region.z || id.y >= Region.w || pixel.x >= HpDraw.Width || pixel.y >= HpDraw.Height)
        return;

    float2 size = float2(HpDraw.Width, HpDraw.Height);
    float2 p = pixel + 0.5;
    float4 here = HpTexture(HpDraw.Input).Load(int3(pixel, 0));

    // Squash and stretch: the pill's own frame, scaled along and across the spring's velocity.
    float2 along = Stretch.xy;
    float2 across = float2(-along.y, along.x);
    float2 q = p - Pill.xy;
    q = dot(q, along) / Stretch.z * along + dot(q, across) / Stretch.w * across;

    // The rounded pill's signed distance (negative inside) and its outward gradient.
    float radius = Shape.x;
    float2 a = abs(q) - Pill.zw + radius;
    float2 outer = max(a, 0);
    float dist = length(outer) + min(max(a.x, a.y), 0) - radius;
    float2 g = outer.x > 0 || outer.y > 0 ? outer : (a.x > a.y ? float2(1, 0) : float2(0, 1));
    g *= float2(q.x < 0 ? -1 : 1, q.y < 0 ? -1 : 1);
    g = dot(g, along) / Stretch.z * along + dot(g, across) / Stretch.w * across;
    g = g / max(length(g), 1e-6);

    float coverage = saturate(0.5 - dist / Shape.z) * Misc.y;
    if (coverage <= 0)
        return;

    // The rim bevel: a quarter circle of radius LensDepth, flat on top. Its slope sets the normal; the rays bend most at the rim.
    float depth = max(Shape.y, 1e-3);
    float k = min(saturate(1 + min(dist, 0) / depth), 0.985);
    float lift = sqrt(1 - k * k);
    float3 n = normalize(float3(g * (k / lift), 1));
    float thickness = depth * max(lift, Shape.w);

    float2 inverse = 1 / size;
    float frost = Optics.z;
    float r = GlassBackdrop(GlassLanding(p, n, Optics.x - Optics.y, thickness) * inverse, frost).r;
    float4 green = GlassBackdrop(GlassLanding(p, n, Optics.x, thickness) * inverse, frost);
    float b = GlassBackdrop(GlassLanding(p, n, Optics.x + Optics.y, thickness) * inverse, frost).b;
    float3 seen = float3(r, green.g, b);

    // Backdrop-luma adaptive tint: the local average under the pill, from a coarse level of the pyramid.
    float luma = dot(GlassBackdrop(Pill.xy * inverse, Misc.w).rgb, float3(0.2126, 0.7152, 0.0722));
    float gain = lerp(1, clamp(0.3 / max(luma, 1e-3), 0.45, 1.8), Misc.x);
    float3 body = lerp(seen, Tint.rgb, Tint.a) * gain;

    // Fresnel (Schlick) on the rim, and the top-lit specular of the bevel.
    float f0 = (Optics.x - 1) / (Optics.x + 1);
    f0 *= f0;
    float fresnel = f0 + (1 - f0) * pow(1 - saturate(n.z), 5);
    float3 h = normalize(Light.yzw + float3(0, 0, 1));
    float shine = Optics.w * fresnel + Light.x * pow(saturate(dot(n, h)), Misc.z);

    float3 glass = body + shine;
    HpRwTexture(HpDraw.Output)[pixel] = float4(lerp(here.rgb, glass, coverage), lerp(here.a, 1, coverage));
}
