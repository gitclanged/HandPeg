// ----- Zero-copy AI bridge kernels (Pass 6.0A, 6.0B-ready): frame <-> NCHW FP16 tensors in the shared VRAM ring -----
//
// The ring (Dx12AiBridge.cs, AiRingLayout) holds per slot: Input NCHW FP16 3 x H x W, then Depth (1 plane), MotionVectors (2 planes),
// AiMatte (1 plane), each part 64 KB aligned. A slot is one raw buffer (RWByteAddressBuffer); two FP16 values share each 32-bit word, so a
// thread handles two horizontal neighbours (inference widths are even). Runs on the NORMAL-priority BackgroundCompute queue only.
//
//   CSAiPack           layer frame -> Input. HpDraw: Input luma (NV12 / P010) or RGBA16F SRV, Aux chroma SRV, Output slot UAV,
//                      Width / Height the tensor size, Flags bit 0 NV12/P010 source, 1 BT.601, 2 full range, 3 BT.2020.
//   CSAiUnpack         one AI output part -> a layer texture (RGBA16F UAV): Input slot UAV, Output texture UAV, More.x the part's byte
//                      offset in the slot, More.y its planes (1 depth / matte, 2 motion vectors).
//   CSAiContractInfer  the contract test's stand-in for HandPeg.AiWorker.exe: Depth = R, MotionVectors = (G, -G), AiMatte = B;
//                      More.x / y / z the three parts' byte offsets.

#include "Bindless.hlsli"

#if __SHADER_TARGET_MAJOR > 6 || (__SHADER_TARGET_MAJOR == 6 && __SHADER_TARGET_MINOR >= 6)
RWByteAddressBuffer AiSlot(uint index) { return ResourceDescriptorHeap[NonUniformResourceIndex(index)]; }
#endif

float3 AiFetch(float2 uv)
{
    if ((HpDraw.Flags & 1) == 0)
    {
        // Linear-light FP16 scene to display-referred values (what image models are trained on).
        float3 linearRgb = saturate(HpTexture(HpDraw.Input).SampleLevel(HpLinearClamp, uv, 0).rgb);
        return exp2(log2(max(linearRgb, 1e-6)) / 2.2);
    }

    float y = HpTexture(HpDraw.Input).SampleLevel(HpLinearClamp, uv, 0).r;
    float2 cbcr = HpTexture(HpDraw.Aux).SampleLevel(HpLinearClamp, uv, 0).rg;
    if ((HpDraw.Flags & 4) == 0)
    {
        y = (y - 16.0 / 255.0) * (255.0 / 219.0);
        cbcr = (cbcr - 16.0 / 255.0) * (255.0 / 224.0);
    }

    cbcr -= 0.5;
    float3 rgb;
    if ((HpDraw.Flags & 2) != 0)
        rgb = float3(y + 1.402 * cbcr.y, y - 0.344136 * cbcr.x - 0.714136 * cbcr.y, y + 1.772 * cbcr.x);
    else if ((HpDraw.Flags & 8) != 0)
        rgb = float3(y + 1.4746 * cbcr.y, y - 0.164553 * cbcr.x - 0.571353 * cbcr.y, y + 1.8814 * cbcr.x);
    else
        rgb = float3(y + 1.5748 * cbcr.y, y - 0.187324 * cbcr.x - 0.468124 * cbcr.y, y + 1.8556 * cbcr.x);
    return saturate(rgb);
}

float AiHalf(RWByteAddressBuffer slot, uint at)
{
    uint word = slot.Load(at & ~3u);
    return f16tof32((at & 2) != 0 ? word >> 16 : word & 0xFFFF);
}

[numthreads(8, 8, 1)]
void CSAiPack(uint3 id : SV_DispatchThreadID)
{
    uint width = HpDraw.Width, height = HpDraw.Height;
    uint x = id.x * 2, y = id.y;
    if (x >= width || y >= height)
        return;
    float3 left = AiFetch((float2(x, y) + 0.5) / float2(width, height));
    float3 right = AiFetch((float2(x + 1, y) + 0.5) / float2(width, height));
    RWByteAddressBuffer slot = AiSlot(HpDraw.Output);
    uint plane = width * height * 2;
    uint at = (y * width + x) * 2;
    slot.Store(at, f32tof16(left.r) | (f32tof16(right.r) << 16));
    slot.Store(plane + at, f32tof16(left.g) | (f32tof16(right.g) << 16));
    slot.Store(2 * plane + at, f32tof16(left.b) | (f32tof16(right.b) << 16));
}

[numthreads(8, 8, 1)]
void CSAiUnpack(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= HpDraw.Width || id.y >= HpDraw.Height)
        return;
    RWByteAddressBuffer slot = AiSlot(HpDraw.Input);
    uint plane = HpDraw.Width * HpDraw.Height * 2;
    uint at = HpDraw.More.x + (id.y * HpDraw.Width + id.x) * 2;
    float first = AiHalf(slot, at);
    float second = HpDraw.More.y > 1 ? AiHalf(slot, at + plane) : 0.0;
    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[id.xy] = float4(first, second, 0.0, 1.0);
}

[numthreads(8, 8, 1)]
void CSAiContractInfer(uint3 id : SV_DispatchThreadID)
{
    uint width = HpDraw.Width, height = HpDraw.Height;
    uint x = id.x * 2, y = id.y;
    if (x >= width || y >= height)
        return;
    RWByteAddressBuffer slot = AiSlot(HpDraw.Input);
    uint plane = width * height * 2;
    uint at = (y * width + x) * 2;
    uint r = slot.Load(at);
    uint g = slot.Load(plane + at);
    uint b = slot.Load(2 * plane + at);
    slot.Store(HpDraw.More.x + at, r);
    slot.Store(HpDraw.More.y + at, g);
    slot.Store(HpDraw.More.y + plane + at, g ^ 0x80008000u);
    slot.Store(HpDraw.More.z + at, b);
}
