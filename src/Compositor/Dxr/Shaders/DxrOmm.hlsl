// ----- The Opacity Micromap baker (Pass 6.0A, lane L4): a plane's alpha into 4-state OMM data on the GPU -----
//
// One thread per 32-bit word: sixteen micro-triangles of 2 bits each (D3D12_RAYTRACING_OPACITY_MICROMAP_FORMAT_OC1_4_STATE), micro-
// triangle k of a word at bits 2k. Root constants (HpDrawIndices): Input the alpha texture's SRV, Output the OMM data's raw UAV,
// Width and Height its size, Flags the subdivision level, Mip the words per triangle, Values.x the opacity and Values.y the alpha cut.
// DxrOmmBaker.BakeCpu is the same bake on the CPU, word for word.

#include "DxrScene.hlsli"

[numthreads(64, 1, 1)]
void CSDxrBakeOmm(uint3 id : SV_DispatchThreadID)
{
    uint words = HpDraw.Mip;
    if (id.x >= 2 * words)
        return;
    uint tri = id.x / words;
    uint first = (id.x % words) * 16;
    Texture2D<float4> alpha = HpTexture(HpDraw.Input);
    int2 size = int2(HpDraw.Width, HpDraw.Height);
    uint word = 0;
    for (uint k = 0; k < 16; k++)
        word |= DxrMicroState(alpha, tri, first + k, HpDraw.Flags, size, HpDraw.Values.x, HpDraw.Values.y) << (2 * k);
    RWByteAddressBuffer output = ResourceDescriptorHeap[HpDraw.Output];
    output.Store(id.x * 4, word);
}
