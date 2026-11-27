// ----- Pass 6.0A5 C: the hardware motion field (D3D12 Video EstimateMotion) in the shader flow's convention -----
//
// ResolveMotionVectorHeap writes one R16G16_SINT vector per 8 x 8 block in quarter pixels, pointing from the input picture back to the
// reference: input(x) = reference(x + v). The shader flow solve's field (Motion.hlsl PSFlowSolve, read by PSMotionBlur and
// PSFlowInterpolate) holds f in its own texels with this(x) = before(x - f), as (f, 0, 1): f = -v / 4 pixels, one field texel a block.
// Bindings: b1 HpDraw: Input the resolved vectors (SRV), Output the field (UAV, RGBA16F), Width / Height the field's size, Values.x the
// scale (-1 / (4 * 8): quarter pixels to block texels, the sign turned).

#include "Bindless.hlsli"

[numthreads(8, 8, 1)]
void CSMotionField(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= HpDraw.Width || id.y >= HpDraw.Height)
        return;
    Texture2D<int4> vectors = ResourceDescriptorHeap[NonUniformResourceIndex(HpDraw.Input)];
    float2 v = (float2)vectors.Load(int3(id.xy, 0)).xy;
    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[id.xy] = float4(v * HpDraw.Values.x, 0, 1);
}
