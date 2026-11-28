// ----- The Fused Single-Pass Look Megakernel (Pass 6.0A, D3D12 compositor; live in the frame graph since Pass 6.0A5 B2) -----
//
// One compute dispatch takes a layer's source (NV12 / P010 planes, or an RGBA16F working texture) through a run of look stages:
//   YUV -> RGB (the source's matrix, YuvRow0..2) -> HDR tone-map (PQ / HLG to SDR, BT.2390 EETF knee, BT.2020 -> BT.709) -> Color Grade ->
//   3D LUT -> Curves (256 x 1) -> Chroma Key -> Vignette -> Film Grain, in registers: no intermediate texture is written between the stages.
// Every stage is a bit of HpDraw.Flags (LookStage), so one pipeline serves every look; a clear bit costs a branch.
// B2 (Pass 6.0A5): the stages the live frame graph fuses (LookFusion.Plan: Grade, LUT, Curve, Key, Vignette) are the ported passes'
// formulas (Effects.hlsl PSColorGrade, PSLut3D, PSToneCurve, PSChromaKey, PSVignette) on straight gamma-encoded colour in FP32, so a fused
// run draws what the ported passes draw (gpu-scene-differential and the parity goldens hold both, HANDPEG_FUSED_KERNELS). The key is
// measured on the clean source, before vignette and grain darken it: its 3 x 3 taps run the pre-key stages on each neighbour, as
// PSChromaKey reads the working texture those stages wrote. Grain cells are source pixels (a scaled output keeps the grain's size on the
// picture). LOOK_TEN_BIT: P010 planes (10 bits in the top of 16) are read at their 10-bit codes, and with LOOK_LINEAR_OUT the result keeps
// its HDR headroom (no clamp to 0..1).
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
    float4 Tone;         // x source peak (nits), y SDR white (nits), z exposure (stops, 0 none), w knee start (0..1 of the target)
    float4 Lift;         // x brightness (PSColorGrade P1)
    float4 Gamma;        // x gamma, y Cb plane gamma, z Cr plane gamma (PSColorGrade P3..P5; y and z 0: no channel balance)
    float4 Gain;         // w saturation (PSColorGrade P2)
    float4 Contrast;     // x contrast (PSColorGrade P0), z LUT strength (1 PSLut3D), w curve strength (1 PSToneCurve)
    float4 Vignette;     // x lens angle (PSVignette P0, 0 none), y roundness (%, P1), z feather (%, P2; 0 none)
    float4 Grain;        // x amount, y size (source texels), z luma response (0 even .. 1 shadows-weighted), w chroma (0 mono .. 1)
    float4 KeyColor;     // rgb the key colour (PSChromaKey P0..P2), w similarity (P3)
    float4 KeyShape;     // x blend (P4), w opacity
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

// The source's gamma-encoded RGB (BT.709 / sRGB as FFmpeg sees it) to linear light and back: the pure 2.4 power of BT.1886.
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

static const float3 LookLuma709 = float3(0.2126, 0.7152, 0.0722);

// ----- The stages (pure functions of straight gamma-encoded colour, FP32, formula for formula the ported passes') -----

// Color Grade (PSColorGrade, eq): contrast about mid grey, brightness and gamma on luma, saturation of the colour's offset from it; with the
// Cb / Cr plane gammas, eq's channel balance.
float3 Grade(float3 c)
{
    float y = dot(c, LookLuma709);
    float v = Contrast.x * (y - 0.5) + 0.5 + Lift.x;
    float graded = v <= 0 ? 0 : min(pow(abs(v), 1 / max(Gamma.x, 0.01)), 1);
    if (Gamma.y <= 0 && Gamma.z <= 0)
        return saturate(graded + Gain.w * (c - y));

    float cb = Gain.w * (c.b - y) / 1.8556 + 0.5;
    float cr = Gain.w * (c.r - y) / 1.5748 + 0.5;
    cb = cb <= 0 ? 0 : min(pow(abs(cb), 1 / max(Gamma.y, 0.01)), 1);
    cr = cr <= 0 ? 0 : min(pow(abs(cr), 1 / max(Gamma.z, 0.01)), 1);
    float r = graded + 1.5748 * (cr - 0.5);
    float b = graded + 1.8556 * (cb - 0.5);
    return saturate(float3(r, (graded - 0.2126 * r - 0.0722 * b) / 0.7152, b));
}

// LUT 3D (PSLut3D): texel-centre addressing, trilinear; Contrast.z blends it in (1: the ported pass).
float3 ApplyLut(float3 c, uint lut)
{
    float size = LutDomain.x;
    if (size < 2)
        return c;
    float3 uvw = saturate(c) * ((size - 1) / size) + 0.5 / size;
    float3 graded = saturate(HpVolume(lut).SampleLevel(HpLinearClamp, uvw, 0).rgb);
    return lerp(c, graded, saturate(Contrast.z));
}

// Curves (PSToneCurve): the 256 x 1 table's R, G and B; Contrast.w blends it in (1: the ported pass).
float3 ApplyCurve(float3 c, uint curve)
{
    Texture2D<float4> table = HpTexture(curve);
    float3 u = saturate(c) * (255.0 / 256.0) + 0.5 / 256.0;
    float3 mapped = float3(table.SampleLevel(HpLinearClamp, float2(u.r, 0.5), 0).r,
                           table.SampleLevel(HpLinearClamp, float2(u.g, 0.5), 0).g,
                           table.SampleLevel(HpLinearClamp, float2(u.b, 0.5), 0).b);
    return lerp(c, saturate(mapped), saturate(Contrast.w));
}

// Vignette (PSVignette): darkening by cos(angle * d)^4 over the half-diagonal distance d of pixel p (black beyond), roundness stretching the
// distance vertically, feather confining it to the outer part.
float VignetteGain(float2 p, float2 size)
{
    float2 middle = size * 0.5;
    float aspect = pow(abs(size.x / max(size.y, 1)), 1 - saturate(Vignette.y / 100));
    float d = length((p - middle) * float2(1, aspect)) / length(middle);
    float feather = Vignette.z > 0 ? clamp(Vignette.z / 100, 0.05, 1) : 1;
    float k = cos(Vignette.x * saturate((d - (1 - feather)) / feather));
    return d > 1 ? 0 : (k * k) * (k * k);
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

// Grain over cells of Grain.y source texels (the source pixel under the output pixel, so a scaled output keeps the grain's size).
float3 ApplyGrain(float3 c, uint2 sourcePixel, uint seed)
{
    uint2 cell = (uint2)(sourcePixel / max(Grain.y, 1));
    float mono = GrainNoise(cell, seed, 0);
    float3 colour = float3(mono, GrainNoise(cell, seed, 1), GrainNoise(cell, seed, 2));
    float3 n = lerp(mono.xxx, colour, saturate(Grain.w));
    float y = saturate(dot(c, LookLuma709));
    // Luma response: mid-tones carry the most grain on film; shadows weighted by z.
    float response = lerp(4 * y * (1 - y), 1 - y, saturate(Grain.z));
    return c + n * Grain.x * 0.1 * response;
}

// Chroma as chromakey measures it (PSChromaKey's KeyChroma): full-range BT.601 U and V, in 0..1 units.
float2 KeyChroma(float3 rgb)
{
    return float2(dot(rgb, float3(-0.16874, -0.33126, 0.5)), dot(rgb, float3(0.5, -0.41869, -0.08131)));
}

// ----- The source -----

// The straight gamma-encoded colour (and alpha) at uv: NV12 / P010 planes through the source's matrix, or an RGBA texel (unpremultiplied
// as Common.hlsli's Unpremul when it holds premultiplied alpha), then the tone-map or the exposure into gamma-encoded SDR.
float3 SourceAt(float2 uv, uint stages, SamplerState sampling, out float alpha)
{
    alpha = 1;
    float3 rgb;
    if ((stages & LOOK_YUV) != 0)
    {
        float3 yuv = float3(HpTexture(HpDraw.Input).SampleLevel(sampling, uv, 0).r, HpTexture(HpDraw.Aux).SampleLevel(sampling, uv, 0).rg);
        // P010 keeps 10 bits in the top of each 16-bit sample: its UNORM reads code * 64 / 65535, the matrix wants code / 1023.
        if ((stages & LOOK_TEN_BIT) != 0)
            yuv *= 65535.0 / 65472.0;
        rgb = float3(dot(YuvRow0.xyz, yuv), dot(YuvRow1.xyz, yuv), dot(YuvRow2.xyz, yuv)) + float3(YuvRow0.w, YuvRow1.w, YuvRow2.w);
    }
    else
    {
        float4 texel = HpTexture(HpDraw.Input).SampleLevel(sampling, uv, 0);
        alpha = texel.a;
        if ((stages & LOOK_PREMULTIPLIED) != 0)
        {
            rgb = alpha > 1e-5 ? texel.rgb / alpha : float3(0, 0, 0);
            alpha = alpha > 1e-5 ? alpha : 0;
        }
        else
        {
            rgb = texel.rgb;
        }
    }

    if ((stages & LOOK_TONEMAP) != 0)
    {
        float3 nits = (stages & LOOK_HLG) != 0 ? HlgToLinear(saturate(rgb), max(Tone.x, 100)) : PqToLinear(saturate(rgb));
        float3 mapped = ToneMap(nits * exp2(Tone.z), max(Tone.x, 100), max(Tone.y, 80), Tone.w);
        return ToGamma(max(mul(Bt2020To709, mapped), 0));
    }

    // SDR: the exposure in linear light (BT.1886); none (Tone.z 0) leaves the encoded values exactly as read.
    return Tone.z != 0 ? ToGamma(ToLinear(rgb) * exp2(Tone.z)) : rgb;
}

// The pre-key stages of straight colour c: Grade, LUT, Curves (what the ported passes before a key wrote into its working texture).
float3 BeforeKey(float3 c, uint stages)
{
    if ((stages & LOOK_GRADE) != 0)
        c = Grade(c);
    if ((stages & LOOK_LUT) != 0)
        c = ApplyLut(c, HpDraw.More.x);
    if ((stages & LOOK_CURVE) != 0)
        c = ApplyCurve(c, HpDraw.More.y);
    return c;
}

[numthreads(8, 8, 1)]
void CSLook(uint3 id : SV_DispatchThreadID)
{
    uint width = HpDraw.Width, height = HpDraw.Height, stages = HpDraw.Flags;
    if (id.x >= width || id.y >= height)
        return;

    // The source at the output pixel's centre inside the sub-rect (bilinear: a layer's Zone 0 scale happens here; at the source's own
    // size each centre lands on a texel centre, so the read is exact).
    float2 local = (id.xy + 0.5) / float2(width, height);
    float2 uv = lerp(UvRect.xy, UvRect.zw, local);
    uint sourceWidth, sourceHeight;
    HpTexture(HpDraw.Input).GetDimensions(sourceWidth, sourceHeight);
    float2 last = float2((float)max(sourceWidth, 1u) - 1, (float)max(sourceHeight, 1u) - 1);
    float2 texel = 1.0 / (last + 1);
    float alpha;
    float3 c = BeforeKey(SourceAt(uv, stages, HpLinearClamp, alpha), stages);
    float keep = 1;

    // Chroma Key (PSChromaKey) on the clean graded source: the mean 3 x 3 chroma distance over sqrt(2) of the neighbours' straight colour
    // after the same pre-key stages (point taps, edge-clamped), against the similarity, ramped over the blend.
    if ((stages & LOOK_KEY) != 0)
    {
        // A transparent tap of a premultiplied working texture reads black (every ported stage wrote it so).
        bool premultiplied = (stages & LOOK_PREMULTIPLIED) != 0;
        float2 key = KeyChroma(saturate(KeyColor.rgb));
        float diff = 0;
        [unroll] for (int y = -1; y <= 1; y++)
        {
            [unroll] for (int x = -1; x <= 1; x++)
            {
                float tapAlpha;
                float3 tap = premultiplied && alpha <= 0 ? float3(0, 0, 0) : c;
                if (x != 0 || y != 0)
                {
                    float3 around = SourceAt(uv + float2(x, y) * texel, stages, HpPointClamp, tapAlpha);
                    tap = premultiplied && tapAlpha <= 0 ? float3(0, 0, 0) : BeforeKey(around, stages);
                }
                float2 d = KeyChroma(saturate(tap)) - key;
                diff += sqrt(dot(d, d) * 0.5);
            }
        }

        diff /= 9;
        keep = KeyShape.x > 0.0001 ? saturate((diff - KeyColor.w) / KeyShape.x) : (diff > KeyColor.w ? 1 : 0);
    }

    float shade = 1;
    if ((stages & LOOK_VIGNETTE) != 0)
        shade = VignetteGain((float2)id.xy, float2(width, height));
    if ((stages & LOOK_GRAIN) != 0)
        c = ApplyGrain(c, (uint2)clamp(uv / texel, 0, last), HpDraw.More.z);

    // Linear or 10-bit output keeps HDR headroom; an SDR source read straight is clamped to the display range as before (the working
    // texture's ported stages clamp inside themselves, so their values arrive in range).
    float3 result = c;
    if ((stages & (LOOK_LINEAR_OUT | LOOK_TEN_BIT)) != 0)
        result = max(result, 0);
    else if ((stages & LOOK_PREMULTIPLIED) == 0)
        result = saturate(result);
    if ((stages & LOOK_LINEAR_OUT) != 0)
        result = ToLinear(result);

    // Premultiplied out: the key's keep scales every channel (PSChromaKey), the vignette only colour (PSVignette keeps alpha).
    float a = alpha * keep * saturate(KeyShape.w);
    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[id.xy] = float4(result * a * shade, a);
}
