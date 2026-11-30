// ----- The fused colour chain (Pass 6.0.1, D3D12 compositor) -----
// One compute dispatch runs a layer's run of point colour packets in the user's order (ColorChain.Plan, ComputeFx.cs): the working texture
// is read and unpremultiplied once, each op applies its ported pass's formula (Effects.hlsl PSColorStudio, PSHueSaturation,
// PSColorTemperature, PSColorBalance), ending in saturate as they do, and the result is premultiplied and written once (RGBA16F UAV): no
// render target ping-pong between the packets. FP32 maths on straight gamma-encoded colour, as the ported passes, so a fused run draws what
// they draw (gpu-scene-differential with HANDPEG_FUSED_KERNELS=0 holds both). Color Studio's curve and LUT are the layer's (one each per
// layer, bound once: HpDraw.Aux and HpDraw.More.x); each Studio op says whether it samples them.
#include "Bindless.hlsli"

#define CHAIN_STUDIO          1
#define CHAIN_HUE_SATURATION  2
#define CHAIN_TEMPERATURE     3
#define CHAIN_BALANCE         4
#define CHAIN_MAX_OPS         8
#define CHAIN_PREMULTIPLIED   0x1

// ColorChainOp (80 bytes): the op, Color Studio's table use and LUT mix, then the packet (P0..P7) and its pair (Q0..Q7).
struct ChainOp
{
    uint Op;
    uint Lut;
    uint Curve;
    float Mix;
    float4 P0123;
    float4 P4567;
    float4 Q0123;
    float4 Q4567;
};

// ColorChainConstants (672 bytes), field for field.
cbuffer ColorChainConstants : register(b0)
{
    uint OpCount;
    uint ChainFlags;
    uint ChainReserved0;
    uint ChainReserved1;
    float4 ChainTables;   // x the layer's LUT size (0: none)
    ChainOp ChainOps[CHAIN_MAX_OPS];
};

float ChainLuma(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }
float ChainMax3(float3 c) { return max(c.r, max(c.g, c.b)); }
float ChainMin3(float3 c) { return min(c.r, min(c.g, c.b)); }

// PSHueSaturation: hue rotation by P0 degrees and saturation P1 in BT.709 YCbCr, luma kept.
float3 ChainHueSaturation(float3 c, float4 p)
{
    float y = ChainLuma(c);
    float cb = (c.b - y) / 1.8556;
    float cr = (c.r - y) / 1.5748;
    float s, k;
    sincos(radians(p.x), s, k);
    float cb2 = (cb * k - cr * s) * p.y;
    float cr2 = (cb * s + cr * k) * p.y;
    float r = y + 1.5748 * cr2;
    float b = y + 1.8556 * cb2;
    float g = (y - 0.2126 * r - 0.0722 * b) / 0.7152;
    return saturate(float3(r, g, b));
}

// PSColorBalance's push for one channel at a lightness (BalancePush).
float ChainBalancePush(float l, float s, float m, float h)
{
    const float a = 4, b = 0.333, scale = 0.7;
    return (s * saturate((b - l) * a + 0.5) + m * saturate((l - b) * a + 0.5) * saturate((1 - l - b) * a + 0.5) + h * saturate((l + b - 1) * a + 0.5)) * scale;
}

// PSColorBalance: P0..P7 = rs gs bs rm gm bm rh gh, Q0 = bh, Q1 = preserve lightness.
float3 ChainBalance(float3 c, float4 p0123, float4 p4567, float4 q0123)
{
    float3 v = saturate(c);
    float l = (ChainMax3(v) + ChainMin3(v)) * 0.5;
    float3 o = v + float3(ChainBalancePush(l, p0123.x, p0123.w, p4567.z), ChainBalancePush(l, p0123.y, p4567.x, p4567.w),
        ChainBalancePush(l, p0123.z, p4567.y, q0123.x));
    if (q0123.y > 0.5)
        o += l - (ChainMax3(o) + ChainMin3(o)) * 0.5;
    return saturate(o);
}

// PSColorTemperature's multiplier (KelvinMultiplier).
float3 ChainKelvin(float kelvin)
{
    float k = kelvin / 100;
    float3 m;
    if (k <= 66)
    {
        m.r = 1;
        m.g = saturate(0.39008157876901960784 * log(k) - 0.63184144378862745098);
    }
    else
    {
        float t = max(k - 60, 0);
        m.r = saturate(1.29293618606274509804 * pow(t, -0.1332047592));
        m.g = saturate(1.12989086089529411765 * pow(t, -0.0755148492));
    }

    m.b = k >= 66 ? 1 : k <= 19 ? 0 : saturate(0.54320678911019607843 * log(max(k - 10, 1e-6)) - 1.19625408914);
    return m;
}

// ----- PSColorStudio (ColorGradeMath.Apply step by step, the same constants; neutral steps skipped) -----
// P0 temperature, P1 tint, P2 exposure (stops), P3..P5 lift r g b, P6 gamma r, P7 contrast; Q0 Q1 gamma g b, Q2..Q4 gain r g b, Q5
// saturation, Q6 vibrance. The host decodes Q7 into the op's Lut (sample the layer's LUT, HpDraw.More.x, size ChainTables.x), Mix and Curve
// (the card's curves in the 256 x 1 table at HpDraw.Aux: R, G, B = channel curve then master), as RunColorStudio's Params2.

float3 ChainStudioToLinear(float3 c) { return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }
float3 ChainStudioToSrgb(float3 c) { return c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1 / 2.4) - 0.055; }

// White-balance gains in linear light (StudioWhiteBalance): red vs blue, green vs both, luma preserved.
float3 ChainStudioWhiteBalance(float temperature, float tint)
{
    float t = clamp(temperature / 100, -1, 1);
    float n = clamp(tint / 100, -1, 1);
    float3 w = float3((1 + 0.3 * t) * (1 + 0.125 * n), 1 - 0.25 * n, (1 - 0.3 * t) * (1 + 0.125 * n));
    return w / ChainLuma(w);
}

// Lift (half range at black), gain (2^x) and gamma (exponent 2^-x) per channel (StudioWheels).
float3 ChainStudioWheels(float3 c, float3 lift, float3 gamma, float3 gain)
{
    c = c + 0.5 * lift * (1 - c);
    c *= exp2(gain);
    return pow(max(c, 0), exp2(-gamma));
}

float3 ChainStudio(float3 v, ChainOp op)
{
    float4 p = op.P0123, p2 = op.P4567, q = op.Q0123, q2 = op.Q4567;
    if (p.z != 0 || p.x != 0 || p.y != 0)
        v = ChainStudioToSrgb(max(ChainStudioToLinear(max(v, 0)) * ChainStudioWhiteBalance(p.x, p.y) * exp2(p.z), 0));

    float3 lift = float3(p.w, p2.x, p2.y), gamma = float3(p2.z, q.x, q.y), gain = float3(q.z, q.w, q2.x);
    if (any(lift != 0) || any(gamma != 0) || any(gain != 0))
        v = ChainStudioWheels(v, lift, gamma, gain);
    if (p2.w != 1)
        v = (v - 0.5) * p2.w + 0.5;
    if (q2.y != 1 || q2.z != 0)
    {
        float y = ChainLuma(v);
        float spread = saturate(ChainMax3(v) - ChainMin3(v));
        v = y + (v - y) * (q2.y * (1 + q2.z * (1 - spread)));
    }

    v = saturate(v);
    if (op.Curve != 0)
    {
        Texture2D<float4> curve = HpTexture(HpDraw.Aux);
        float3 u = v * (255.0 / 256.0) + 0.5 / 256.0;
        v = saturate(float3(curve.SampleLevel(HpLinearClamp, float2(u.r, 0.5), 0).r, curve.SampleLevel(HpLinearClamp, float2(u.g, 0.5), 0).g,
            curve.SampleLevel(HpLinearClamp, float2(u.b, 0.5), 0).b));
    }

    float n = ChainTables.x;
    if (op.Lut != 0 && n >= 2 && op.Mix > 0)
    {
        float3 at = v * ((n - 1) / n) + 0.5 / n;
        v = lerp(v, saturate(HpVolume(HpDraw.More.x).SampleLevel(HpLinearClamp, at, 0).rgb), saturate(op.Mix));
    }

    return v;
}

// PSColorTemperature: P0 kelvin, P1 mix, P2 preserve lightness 0..1.
float3 ChainTemperature(float3 v, float4 p)
{
    float3 n = lerp(v, v * ChainKelvin(p.x), p.y);
    float l0 = ChainMax3(v) + ChainMin3(v) + 1e-6;
    float l1 = ChainMax3(n) + ChainMin3(n) + 1e-6;
    n = lerp(n, n * (l0 / l1), p.z);
    return saturate(n);
}

[numthreads(8, 8, 1)]
void CSColorChain(uint3 id : SV_DispatchThreadID)
{
    uint width = HpDraw.Width, height = HpDraw.Height;
    if (id.x >= width || id.y >= height)
        return;

    // The working texture at the output's own size: each thread its own texel, exact.
    float4 source = HpTexture(HpDraw.Input).Load(int3(id.xy, 0));
    bool premultiplied = (ChainFlags & CHAIN_PREMULTIPLIED) != 0;
    float alpha = source.a;
    float3 c = premultiplied ? (alpha > 0 ? source.rgb / alpha : float3(0, 0, 0)) : source.rgb;
    uint count = min(OpCount, (uint)CHAIN_MAX_OPS);
    for (uint k = 0; k < count; k++)
    {
        uint op = ChainOps[k].Op;
        if (op == CHAIN_STUDIO)
            c = ChainStudio(c, ChainOps[k]);
        else if (op == CHAIN_HUE_SATURATION)
            c = ChainHueSaturation(c, ChainOps[k].P0123);
        else if (op == CHAIN_TEMPERATURE)
            c = ChainTemperature(c, ChainOps[k].P0123);
        else if (op == CHAIN_BALANCE)
            c = ChainBalance(c, ChainOps[k].P0123, ChainOps[k].P4567, ChainOps[k].Q0123);
    }

    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[id.xy] = premultiplied ? float4(c * alpha, alpha) : float4(c, alpha);
}
