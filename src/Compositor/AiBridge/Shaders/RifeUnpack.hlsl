// ----- RIFE frame generation: the in-between picture back into a layer texture (RifeBridge.cs) -----
//
//   CSRifeUnpack   the RIFE ring slot's Output part (NCHW FP16, 3 x H x W, display gamma, as CSAiPack wrote the frames) -> an RGBA16F
//                  texture (UAV) in linear light: Input the part's raw UAV, Output the texture's UAV, Width x Height the ring's size.

#include "Bindless.hlsli"

RWByteAddressBuffer RifePart(uint index) { return ResourceDescriptorHeap[NonUniformResourceIndex(index)]; }

float RifeHalf(RWByteAddressBuffer part, uint at)
{
    uint word = part.Load(at & ~3u);
    return f16tof32((at & 2) != 0 ? word >> 16 : word & 0xFFFF);
}

[numthreads(8, 8, 1)]
void CSRifeUnpack(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= HpDraw.Width || id.y >= HpDraw.Height)
        return;
    RWByteAddressBuffer part = RifePart(HpDraw.Input);
    uint plane = HpDraw.Width * HpDraw.Height * 2;
    uint at = (id.y * HpDraw.Width + id.x) * 2;
    float3 shown = saturate(float3(RifeHalf(part, at), RifeHalf(part, at + plane), RifeHalf(part, at + 2 * plane)));
    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[id.xy] = float4(exp2(log2(max(shown, 1e-6)) * 2.2), 1.0);
}
