// ----- The Fused Single-Pass Linear-FP16 Look Megakernel (Pass 6.0A, D3D12 compositor) -----
//
// One compute dispatch takes a layer's source (NV12 / P010 planes or RGBA16F) to its graded, keyed, premultiplied working texture:
//   YUV -> RGB (the source's matrix, YuvRow0..2) -> HDR tone-map (PQ / HLG to SDR, BT.2390 EETF knee, BT.2020 -> BT.709) -> Color Studio
//   (lift / gamma / gain, contrast about a pivot, saturation, temperature and tint, in linear light) -> 3D LUT -> Curves (256 x 1) ->
//   Vignette -> Film Grain -> Chroma Key, in registers: no intermediate texture is written between the stages (zero VRAM ping-pong).
// Every stage is a bit of LookConstants.Stages (Dx12Look.cs, LookStage), so one pipeline serves every look; a clear bit costs a branch.
// Precision: the display-referred stages (LUT, Curves, Vignette, Grain, Key) run in 'half' (native FP16 on GPUs with
// Native16BitShaderOps; the build's .fp32 variant elsewhere). Linear light (the EOTFs, the tone-map and the grade) stays FP32: dark linear
// values fall below FP16's smallest normal (6.1e-5, an 8-bit code value near 4 at gamma 2.4) and GPUs that flush FP16 denormals (Adreno,
// WARP) would crush them to black; the self-test (Dx12SelfTest look-neutral) catches exactly that.
// Output convention matches the rest of the compositor (Common.hlsli): premultiplied alpha in the source's gamma-encoded RGB, unless
// LOOK_LINEAR_OUT asks for linear light (the SPD bloom / halation pyramid and Liquid Glass's backdrop read linear FP16).
//
// Bindings: b0 LookConstants (root CBV), b1 HpDraw (Bindless.hlsli): Input luma or RGBA SRV, Aux chroma SRV, Output UAV, Width / Height
// the output size, More.x the LUT (Texture3D SRV), More.y the curve table (256 x 1 SRV), More.z the grain seed.

#include "Bindless.hlsli"

#define LOOK_YUV            0x0001
#define LOOK_TONEMAP        0x0002
#define LOOK_GRADE          0x0004
#define LOOK_LUT            0x0008
#define LOOK_CURVE          0x0010
#define LOOK_VIGNETTE       0x0020
#define LOOK_GRAIN          0x0040
#define LOOK_KEY            0x0080
#define LOOK_LINEAR_OUT     0x0100
#define LOOK_TEN_BIT        0x0200
#define LOOK_HLG            0x0400
#define LOOK_PREMULTIPLIED  0x0800

cbuffer LookConstants : register(b0)
{
    float4 YuvRow0;      // rgb = (dot(Row0.xyz, yuv) + Row0.w, ...), as PassConstants
    float4 YuvRow1;
    float4 YuvRow2;
    float4 UvRect;       // the source sub-rect sampled (u0, v0, u1, v1)
    float4 Tone;         // x source peak (nits), y SDR white (nits), z exposure (stops), w knee start (0..1 of the target)
    float4 Lift;         // rgb lift (additive in shadows), w temperature (-1 cool .. 1 warm)
    float4 Gamma;        // rgb gamma (1 neutral), w tint (-1 green .. 1 magenta)
    float4 Gain;         // rgb gain (1 neutral), w saturation (1 neutral)
    float4 Contrast;     // x contrast (1 neutral), y pivot (linear, 0.18 mid grey), z LUT strength, w curve strength
    float4 Vignette;     // x amount (-1 .. 1, darkening positive), y midpoint (0..1), z feather (0..1), w roundness (0..1)
    float4 Grain;        // x amount, y size (texels), z luma response (0 even .. 1 shadows-weighted), w chroma (0 mono .. 1)
    float4 KeyColor;     // rgb the key colour (gamma-encoded RGB), w tolerance
    float4 KeyShape;     // x softness, y spill suppression (0..1), z matte gamma, w opacity
    float4 LutDomain;    // x LUT size (texels per side), y 1 / size, z, w unused
};

// ----- Transfer functions (FP32: the PQ curve spans 0..10000 nits) -----

float3 PqToLinear(float3 e)
{
    const float m1 = 0.1593017578125, m2 = 78.84375, c1 = 0.8359375, c2 = 18.8515625, c3 = 18.6875;
    float3 p = pow(saturate(e), 1.0 / m2);
    return pow(max(max(p - c1, 0) / max(c2 - c3 * p, 1e-6), 0), 1.0 / m1) * 10000.0;
}

float3 HlgToLinear(float3 e, float peak)
{
    const float a = 0.17883277, b = 0.28466892, c = 0.55991073;
    float3 low = e * e / 3.0;
    float3 high = (exp((e - c) / a) + b) / 12.0;
    float3 scene = lerp(low, high, step(0.5, e));
    // BT.2100 OOTF at the display's peak (system gamma 1.2 at 1000 nits).
    float gamma = 1.2 + 0.42 * log10(max(peak, 1) / 1000.0);
    float y = dot(scene, float3(0.2627, 0.6780, 0.0593));
    return scene * pow(max(y, 1e-6), gamma - 1) * peak;
}

// The source's gamma-encoded RGB (BT.709 / sRGB as FFmpeg sees it) to linear light and back: the pure 2.4 power of BT.1886, so the look
// stages work in linear light and the encoding round-trips exactly where no stage changes a pixel.
float3 ToLinear(float3 v) { return pow(max(v, 0), 2.4); }

float3 ToGamma(float3 v) { return pow(max(v, 0), 1.0 / 2.4); }

// BT.2390 EETF: a Hermite knee from KS to the target peak; below KS the signal passes unchanged (in normalised PQ-free linear terms).
float3 ToneMap(float3 nits, float sourcePeak, float white, float kneeStart)
{
    float3 x = nits / max(sourcePeak, white);
    float target = white / max(sourcePeak, white);
    float ks = saturate(kneeStart) * target;
    float3 t = saturate((x - ks) / max(1 - ks, 1e-4));
    float3 t2 = t * t, t3 = t2 * t;
    float3 knee = (2 * t3 - 3 * t2 + 1) * ks + (t3 - 2 * t2 + t) * (1 - ks) + (-2 * t3 + 3 * t2) * target;
    float3 mapped = x < ks ? x : knee;
    return mapped / max(target, 1e-4);
}

static const float3x3 Bt2020To709 = float3x3(
     1.6605, -0.5876, -0.0728,
    -0.1246,  1.1329, -0.0083,
    -0.0182, -0.1006,  1.1187);

static const half3 HalfLuma709 = half3(0.2126, 0.7152, 0.0722);

// ----- The stages (every one a pure function of the pixel: the grade in FP32 linear light, the display-referred ones in half) -----

float3 Grade(float3 lin)
{
    // Temperature and tint as a white-balance gain pair (warm lifts red and lowers blue; tint moves green against magenta).
    float3 balance = float3(1 + 0.25 * Lift.w, 1 - 0.25 * Gamma.w, 1 - 0.25 * Lift.w);
    float3 c = lin * balance;

    // Lift / gamma / gain (ASC CDL slope-offset-power order on linear light).
    c = c * Gain.rgb + Lift.rgb * (1 - saturate(c));
    c = pow(max(c, 0), 1.0 / max(Gamma.rgb, 0.01));

    // Contrast about the pivot, in log2 space (filmic: the pivot stays put, highlights and shadows spread evenly).
    float pivot = max(Contrast.y, 1e-3);
    c = exp2(log2(max(c, 1e-7) / pivot) * Contrast.x) * pivot;

    float y = dot(c, float3(0.2126, 0.7152, 0.0722));
    return max(lerp(float3(y, y, y), c, Gain.w), 0);
}

half3 ApplyLut(half3 gammaRgb, uint lut)
{
    // Texel-centre addressing: 0 and 1 land on the first and last texel centres.
    float size = max(LutDomain.x, 2);
    float3 uvw = saturate((float3)gammaRgb) * ((size - 1) / size) + 0.5 / size;
    half3 graded = (half3)HpVolume(lut).SampleLevel(HpLinearClamp, uvw, 0).rgb;
    return lerp(gammaRgb, graded, (half)saturate(Contrast.z));
}

half3 ApplyCurve(half3 gammaRgb, uint curve)
{
    Texture2D<float4> table = HpTexture(curve);
    float3 u = saturate((float3)gammaRgb) * (255.0 / 256.0) + 0.5 / 256.0;
    half3 mapped = half3((half)table.SampleLevel(HpLinearClamp, float2(u.r, 0.5), 0).r,
                         (half)table.SampleLevel(HpLinearClamp, float2(u.g, 0.5), 0).g,
                         (half)table.SampleLevel(HpLinearClamp, float2(u.b, 0.5), 0).b);
    return lerp(gammaRgb, mapped, (half)saturate(Contrast.w));
}

half VignetteGain(float2 uv, float2 size)
{
    // Distance from the centre, 1 at the corners, with roundness blending the frame's aspect (0 follows the frame, 1 a circle).
    float2 d = uv - 0.5;
    float s = lerp(1, size.x / max(size.y, 1), saturate(Vignette.w));
    d.x *= s;
    float r = length(d) / (0.5 * sqrt(s * s + 1));
    float midpoint = saturate(Vignette.y), feather = max(Vignette.z, 0.01);
    float fall = smoothstep(midpoint, midpoint + feather, r);
    return (half)(1 - Vignette.x * fall);
}

// A stateless hash (PCG) of the pixel and the frame's seed: grain that never repeats frame to frame and costs no texture.
uint Pcg(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

float GrainNoise(uint2 cell, uint seed, uint channel)
{
    uint h = Pcg(cell.x + Pcg(cell.y + Pcg(seed * 3u + channel)));
    // Sum of two uniforms: a triangular distribution in -1..1 (film grain is close to Gaussian; this is cheap and bounded).
    float a = (h & 0xFFFFu) / 65535.0, b = (h >> 16) / 65535.0;
    return a + b - 1;
}

half3 ApplyGrain(half3 gammaRgb, uint2 pixel, uint seed)
{
    uint2 cell = (uint2)(pixel / max(Grain.y, 1));
    float mono = GrainNoise(cell, seed, 0);
    float3 colour = float3(mono, GrainNoise(cell, seed, 1), GrainNoise(cell, seed, 2));
    float3 n = lerp(mono.xxx, colour, saturate(Grain.w));
    half y = dot(gammaRgb, HalfLuma709);
    // Luma response: mid-tones carry the most grain on film; shadows weighted by z.
    half response = (half)lerp(4 * y * (1 - y), 1 - y, saturate(Grain.z));
    return gammaRgb + (half3)(n * Grain.x * 0.1) * response;
}

// Chroma key in YCbCr distance (BT.709): 1 keeps the pixel, 0 removes it; spill suppression pulls the key's hue out of the edge.
half KeyMatte(half3 gammaRgb, out half3 despilled)
{
    float3 c = (float3)gammaRgb, k = KeyColor.rgb;
    float2 cc = float2(dot(c, float3(-0.1146, -0.3854, 0.5)), dot(c, float3(0.5, -0.4542, -0.0458)));
    float2 kc = float2(dot(k, float3(-0.1146, -0.3854, 0.5)), dot(k, float3(0.5, -0.4542, -0.0458)));
    float distance = length(cc - kc);
    float tolerance = max(KeyColor.w, 1e-3), softness = max(KeyShape.x, 1e-3);
    float matte = saturate((distance - tolerance) / softness);
    matte = pow(matte, max(KeyShape.z, 0.05));

    // Spill: the key's dominant channel is limited to the mean of the other two, scaled by how near the pixel is to the key.
    float3 spill = c;
    uint dominant = k.g >= k.r && k.g >= k.b ? 1u : (k.b >= k.r ? 2u : 0u);
    float limit = dominant == 1u ? (c.r + c.b) * 0.5 : (dominant == 2u ? (c.r + c.g) * 0.5 : (c.g + c.b) * 0.5);
    float amount = saturate(KeyShape.y) * (1 - matte * 0.5);
    if (dominant == 1u)
        spill.g = lerp(c.g, min(c.g, limit), amount);
    else if (dominant == 2u)
        spill.b = lerp(c.b, min(c.b, limit), amount);
    else
        spill.r = lerp(c.r, min(c.r, limit), amount);
    despilled = (half3)spill;
    return (half)matte;
}

[numthreads(8, 8, 1)]
void CSLook(uint3 id : SV_DispatchThreadID)
{
    uint width = HpDraw.Width, height = HpDraw.Height, stages = HpDraw.Flags;
    if (id.x >= width || id.y >= height)
        return;

    // The source, sampled at the output pixel's centre inside the sub-rect (bilinear: a layer's Zone 0 scale happens here).
    float2 local = (id.xy + 0.5) / float2(width, height);
    float2 uv = lerp(UvRect.xy, UvRect.zw, local);
    float alpha = 1;
    float3 rgb;
    if ((stages & LOOK_YUV) != 0)
    {
        float y = HpTexture(HpDraw.Input).SampleLevel(HpLinearClamp, uv, 0).r;
        float2 cbcr = HpTexture(HpDraw.Aux).SampleLevel(HpLinearClamp, uv, 0).rg;
        float3 yuv = float3(y, cbcr);
        rgb = float3(dot(YuvRow0.xyz, yuv), dot(YuvRow1.xyz, yuv), dot(YuvRow2.xyz, yuv)) + float3(YuvRow0.w, YuvRow1.w, YuvRow2.w);
    }
    else
    {
        float4 texel = HpTexture(HpDraw.Input).SampleLevel(HpLinearClamp, uv, 0);
        alpha = texel.a;
        rgb = (stages & LOOK_PREMULTIPLIED) != 0 && alpha > 1e-5 ? texel.rgb / alpha : texel.rgb;
    }

    // Linear light: HDR sources through their EOTF and the EETF knee to SDR (BT.2020 to BT.709), SDR through BT.1886.
    float3 lin;
    if ((stages & LOOK_TONEMAP) != 0)
    {
        float3 nits = (stages & LOOK_HLG) != 0 ? HlgToLinear(saturate(rgb), max(Tone.x, 100)) : PqToLinear(saturate(rgb));
        float3 mapped = ToneMap(nits * exp2(Tone.z), max(Tone.x, 100), max(Tone.y, 80), Tone.w);
        lin = max(mul(Bt2020To709, mapped), 0);
    }
    else
    {
        lin = ToLinear(rgb) * exp2(Tone.z);
    }

    if ((stages & LOOK_GRADE) != 0)
        lin = Grade(lin);

    // The display-referred stages (LUT, curves, grain, key) work on gamma-encoded values, as the user's LUTs and curves are authored.
    half3 c = (half3)ToGamma(lin);
    if ((stages & LOOK_LUT) != 0)
        c = ApplyLut(c, HpDraw.More.x);
    if ((stages & LOOK_CURVE) != 0)
        c = ApplyCurve(c, HpDraw.More.y);
    if ((stages & LOOK_VIGNETTE) != 0)
        c *= VignetteGain(local, float2(width, height));
    if ((stages & LOOK_GRAIN) != 0)
        c = ApplyGrain(c, id.xy, HpDraw.More.z);

    half a = (half)alpha;
    if ((stages & LOOK_KEY) != 0)
    {
        half3 despilled;
        a *= KeyMatte(c, despilled);
        c = despilled;
    }

    a *= (half)saturate(KeyShape.w);
    float3 result = saturate((float3)c);
    if ((stages & LOOK_LINEAR_OUT) != 0)
        result = ToLinear(result);
    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[id.xy] = float4(result * (float)a, (float)a);
}
