// ----- Single-Pass Downsample (AMD FidelityFX SPD style) linear-FP16 mip pyramid, film Halation / Bloom (Pass 6.0A) -----
//
// CSSpdDownsample builds up to 12 mips of a linear-light RGBA16F picture in ONE dispatch: each 256-thread group reduces a 64 x 64 tile of
// mip 0 to mips 1..6 in groupshared memory (one VRAM write per mip texel, no read back), then the last group to finish (a globally coherent
// atomic counter) reduces the groups' mip 6 to mips 7..12. A 4K frame (3840 x 2160) is 60 x 34 groups and one tail: under a millisecond on
// a mid-range GPU, where a mip chain of pixel-shader passes costs a pass, a barrier and a full read per level.
// The pyramid is reusable: Halation / Bloom reads it below, and the Liquid Glass lane samples it as the frosted backdrop
// (Dx12Bindless.LayerBackdrop).
//
// Level 1 can apply a soft-knee bright pass with Karis (1 / (1 + luma)) weights (SPD_BRIGHT): bloom of only the highlights, without
// fireflies from single hot texels. Without it the pyramid is a plain 2 x 2 box reduction (the backdrop's).
//
// Bindings: b0 SpdConstants (root CBV), b1 HpDraw: Input the source SRV (mip 0, its own texture), Width / Height mip 0's size,
// Flags SPD_* bits, Values.x the bright-pass threshold (linear), Values.y its knee.

#include "Bindless.hlsli"

#define SPD_BRIGHT 1

cbuffer SpdConstants : register(b0)
{
    uint4 MipUavs[3];   // the UAV heap index of mip 1..12 (MipUavs[0].x = mip 1)
    uint MipCount;      // mips to write below mip 0 (1..12)
    uint GroupCount;    // groups in the dispatch (the last of them runs the tail)
    uint CounterUav;    // RWByteAddressBuffer (raw) heap index: the atomic counter at byte 0, zeroed by the host before the dispatch
    uint GroupsX;       // groups across (the dispatch is GroupsX x GroupsY)
};

groupshared half4 SpdTexels[32 * 32];
groupshared uint SpdLast;

uint MipUav(uint mip)
{
    uint index = mip - 1;
    uint4 four = MipUavs[index / 4];
    uint lane = index % 4;
    return lane == 0 ? four.x : (lane == 1 ? four.y : (lane == 2 ? four.z : four.w));
}

static const half3 SpdLuma = half3(0.2126, 0.7152, 0.0722);

// The bright pass (linear light): a quadratic soft knee about the threshold, as film bloom passes do.
half4 BrightPass(half4 c)
{
    float threshold = HpDraw.Values.x, knee = max(HpDraw.Values.y, 1e-4);
    float brightness = max(max((float)c.r, (float)c.g), (float)c.b);
    float soft = clamp(brightness - threshold + knee, 0, 2 * knee);
    soft = soft * soft / (4 * knee);
    float contribution = max(soft, brightness - threshold) / max(brightness, 1e-4);
    return half4(c.rgb * (half)contribution, c.a);
}

// 2 x 2 reduction: a plain box, or Karis-weighted (each texel weighs 1 / (1 + luma)) when bright-passed.
half4 Reduce(half4 a, half4 b, half4 c, half4 d, bool karis)
{
    if (!karis)
        return (a + b + c + d) * (half)0.25;
    half wa = (half)1 / (1 + dot(a.rgb, SpdLuma)), wb = (half)1 / (1 + dot(b.rgb, SpdLuma));
    half wc = (half)1 / (1 + dot(c.rgb, SpdLuma)), wd = (half)1 / (1 + dot(d.rgb, SpdLuma));
    return (a * wa + b * wb + c * wc + d * wd) / max(wa + wb + wc + wd, (half)1e-3);
}

void Store(uint mip, uint2 at, half4 value)
{
    if (mip > MipCount)
        return;
    RWTexture2D<float4> target = HpRwTexture(MipUav(mip));
    target[at] = (float4)value;
}

// Mip 0 to mip 1 for one 2 x 2 footprint (edge-clamped), bright-passed when asked.
half4 FirstLevel(Texture2D<float4> source, uint2 texel, bool bright)
{
    int2 last = int2((int)HpDraw.Width - 1, (int)HpDraw.Height - 1);
    int2 p = int2(texel * 2);
    half4 a = (half4)source.Load(int3(min(p, last), 0));
    half4 b = (half4)source.Load(int3(min(p + int2(1, 0), last), 0));
    half4 c = (half4)source.Load(int3(min(p + int2(0, 1), last), 0));
    half4 d = (half4)source.Load(int3(min(p + int2(1, 1), last), 0));
    if (bright)
    {
        a = BrightPass(a);
        b = BrightPass(b);
        c = BrightPass(c);
        d = BrightPass(d);
    }

    return Reduce(a, b, c, d, bright);
}

// The levels a group reduces in groupshared memory: 'side' texels of the level below (in SpdTexels, side x side) to side / 2 of this one.
void ReduceShared(uint thread, uint side, uint mip, uint2 base)
{
    uint half_ = side / 2;
    half4 value = 0;
    bool active = thread < half_ * half_;
    uint2 at = uint2(thread % max(half_, 1), thread / max(half_, 1));
    if (active)
    {
        uint2 p = at * 2;
        value = Reduce(SpdTexels[p.y * 32 + p.x], SpdTexels[p.y * 32 + p.x + 1], SpdTexels[(p.y + 1) * 32 + p.x], SpdTexels[(p.y + 1) * 32 + p.x + 1], false);
        Store(mip, base * half_ + at, value);
    }

    GroupMemoryBarrierWithGroupSync();
    if (active)
        SpdTexels[at.y * 32 + at.x] = value;
    GroupMemoryBarrierWithGroupSync();
}

[numthreads(256, 1, 1)]
void CSSpdDownsample(uint3 group : SV_GroupID, uint3 threadId : SV_GroupThreadID)
{
    uint thread = threadId.x;
    Texture2D<float4> source = HpTexture(HpDraw.Input);
    bool bright = (HpDraw.Flags & SPD_BRIGHT) != 0;

    // Mip 1: the group's 32 x 32 texels of it, four per thread (each four mip-0 loads).
    for (uint i = thread; i < 32 * 32; i += 256)
    {
        uint2 local = uint2(i % 32, i / 32);
        uint2 texel = group.xy * 32 + local;
        half4 value = FirstLevel(source, texel, bright);
        Store(1, texel, value);
        SpdTexels[i] = value;
    }

    GroupMemoryBarrierWithGroupSync();

    // Mips 2..6 on chip: 32 -> 16 -> 8 -> 4 -> 2 -> 1.
    uint side = 32;
    for (uint mip = 2; mip <= 6; mip++)
    {
        ReduceShared(thread, side, mip, group.xy);
        side /= 2;
    }

    if (MipCount <= 6)
        return;

    // The last group to finish runs the tail: mip 6 (one texel per group, 64 x 64 at most: mip 0 up to 4096 x 4096) to mips 7..12. Each
    // group leaves its mip 6 texel in the counter buffer (raw, so no typed UAV load is needed), then counts itself done.
    globallycoherent RWByteAddressBuffer counter = ResourceDescriptorHeap[CounterUav];
    if (thread == 0)
    {
        counter.Store4(16 + (group.y * GroupsX + group.x) * 16, asuint((float4)SpdTexels[0]));
        DeviceMemoryBarrier();
        uint before;
        counter.InterlockedAdd(0, 1, before);
        SpdLast = before == GroupCount - 1 ? 1u : 0u;
    }

    GroupMemoryBarrierWithGroupSync();
    if (SpdLast == 0)
        return;

    // Every other group's texel is written before its count (the atomic orders this group after them): mip 7 from four of them each.
    uint2 extent = uint2(max(GroupsX, 1), max(GroupCount / max(GroupsX, 1), 1));
    for (uint j = thread; j < 32 * 32; j += 256)
    {
        uint2 p = uint2(j % 32, j / 32) * 2;
        uint2 q0 = min(p, extent - 1), q1 = min(p + uint2(1, 0), extent - 1), q2 = min(p + uint2(0, 1), extent - 1), q3 = min(p + 1, extent - 1);
        half4 a = (half4)asfloat(counter.Load4(16 + (q0.y * GroupsX + q0.x) * 16));
        half4 b = (half4)asfloat(counter.Load4(16 + (q1.y * GroupsX + q1.x) * 16));
        half4 c = (half4)asfloat(counter.Load4(16 + (q2.y * GroupsX + q2.x) * 16));
        half4 d = (half4)asfloat(counter.Load4(16 + (q3.y * GroupsX + q3.x) * 16));
        half4 value = Reduce(a, b, c, d, false);
        Store(7, p / 2, value);
        SpdTexels[(p.y / 2) * 32 + p.x / 2] = value;
    }

    GroupMemoryBarrierWithGroupSync();
    side = 32;
    for (uint tail = 8; tail <= 12; tail++)
    {
        ReduceShared(thread, side, tail, uint2(0, 0));
        side /= 2;
    }
}

// ----- Bloom / Halation from the pyramid -----

// One upsample step, coarse to fine: Output = Aux (this level of the pyramid) + tent(Input, the accumulated coarser level) * Values.x.
// Width / Height this level's size.
[numthreads(8, 8, 1)]
void CSBloomUpsample(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= HpDraw.Width || id.y >= HpDraw.Height)
        return;
    float2 texel = 1.0 / float2(HpDraw.Width, HpDraw.Height);
    float2 uv = (id.xy + 0.5) * texel;
    Texture2D<float4> coarse = HpTexture(HpDraw.Input);
    // 3 x 3 tent at the fine level's texel spacing (bilinear taps of the half-size level), the filter of the classic bloom upsample.
    float4 sum = coarse.SampleLevel(HpLinearClamp, uv, 0) * 4;
    sum += (coarse.SampleLevel(HpLinearClamp, uv + float2(-texel.x, 0), 0) + coarse.SampleLevel(HpLinearClamp, uv + float2(texel.x, 0), 0)
          + coarse.SampleLevel(HpLinearClamp, uv + float2(0, -texel.y), 0) + coarse.SampleLevel(HpLinearClamp, uv + float2(0, texel.y), 0)) * 2;
    sum += coarse.SampleLevel(HpLinearClamp, uv - texel, 0) + coarse.SampleLevel(HpLinearClamp, uv + texel, 0)
         + coarse.SampleLevel(HpLinearClamp, uv + float2(texel.x, -texel.y), 0) + coarse.SampleLevel(HpLinearClamp, uv + float2(-texel.x, texel.y), 0);
    float4 fine = HpTexture(HpDraw.Aux).Load(int3(id.xy, 0));
    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[id.xy] = fine + sum / 16 * HpDraw.Values.x;
}

#define HALATION_RED 1

// The glow onto the picture: Input the picture (premultiplied, gamma-encoded: Common.hlsli), Aux the accumulated bloom (linear), Output
// the result. Values.x intensity, Values.yzw the glow's tint (linear RGB: white for bloom, red-orange for film halation, where light
// scattered back through the film's base exposes the red layer first). Flags bit 0 halation: the glow follows the picture's red channel.
[numthreads(8, 8, 1)]
void CSHalationComposite(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= HpDraw.Width || id.y >= HpDraw.Height)
        return;
    float2 uv = (id.xy + 0.5) / float2(HpDraw.Width, HpDraw.Height);
    float4 picture = HpTexture(HpDraw.Input).Load(int3(id.xy, 0));
    // Linear light in FP32: dark linear values are below FP16's smallest normal (Look.hlsl's precision note).
    float3 glow = HpTexture(HpDraw.Aux).SampleLevel(HpLinearClamp, uv, 0).rgb;
    if ((HpDraw.Flags & HALATION_RED) != 0)
        glow = float3(glow.r, glow.r * 0.35, glow.r * 0.12);
    float a = picture.a;
    float3 straight = a > 1e-5 ? picture.rgb / a : 0;
    float3 lin = pow(max(straight, 0), 2.4) + glow * HpDraw.Values.yzw * HpDraw.Values.x;
    float3 encoded = pow(saturate(lin), 1.0 / 2.4);
    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[id.xy] = float4(encoded * a, a);
}
