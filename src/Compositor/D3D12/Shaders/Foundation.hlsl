// ----- Foundation kernels of the D3D12 compositor (Pass 6.0A) -----
//
// Small utilities every lane uses, and the build's proof that the binding contract (Bindless.hlsli) compiles to Shader Model 6.6 DXIL:
// CSClearFloat4 fills a texture (the first write of an aliased transient where no pass writes it whole), CSCopyFloat4 copies one texture
// into another of the same size (a format-converting copy, which CopyResource cannot do).

#include "Bindless.hlsli"

[numthreads(8, 8, 1)]
void CSClearFloat4(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= HpDraw.Width || id.y >= HpDraw.Height)
        return;
    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[id.xy] = HpDraw.Values;
}

[numthreads(8, 8, 1)]
void CSCopyFloat4(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= HpDraw.Width || id.y >= HpDraw.Height)
        return;
    Texture2D<float4> input = HpTexture(HpDraw.Input);
    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[id.xy] = input.Load(int3(id.xy, 0));
}
