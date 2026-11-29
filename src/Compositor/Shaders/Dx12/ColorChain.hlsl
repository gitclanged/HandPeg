// ----- The fused colour chain (Pass 6.0.1, D3D12 compositor) -----
// One compute dispatch runs a layer's run of point colour packets in the user's order (ColorChain.Plan, ComputeFx.cs): the working texture
// is read and unpremultiplied once, each op applies its ported pass's formula (Effects.hlsl PSHueSaturation, PSColorTemperature,
// PSColorBalance), ending in saturate as they do, and the result is premultiplied and written once (RGBA16F UAV): no render target
// ping-pong between the packets. FP32 maths on straight gamma-encoded colour, as the ported passes, so a fused run draws what they draw
// (gpu-scene-differential with HANDPEG_FUSED_KERNELS=0 holds both). CHAIN_STUDIO (PSColorStudio) is reserved: ColorChain.StudioFused keeps
// Color Studio out of the plan until it is ported here.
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
        if (op == CHAIN_HUE_SATURATION)
            c = ChainHueSaturation(c, ChainOps[k].P0123);
        else if (op == CHAIN_TEMPERATURE)
            c = ChainTemperature(c, ChainOps[k].P0123);
        else if (op == CHAIN_BALANCE)
            c = ChainBalance(c, ChainOps[k].P0123, ChainOps[k].P4567, ChainOps[k].Q0123);
    }

    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[id.xy] = premultiplied ? float4(c * alpha, alpha) : float4(c, alpha);
}
