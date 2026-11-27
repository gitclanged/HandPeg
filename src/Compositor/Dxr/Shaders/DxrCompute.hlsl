// ----- Raytraced 2.5D effects, tier 3: the pure DX12 compute fallback (Pass 6.0A, lane L4) -----
//
// Every D3D12 device that runs the bindless DXIL (D3D12 WARP, ARM64 Adreno, Pascal): the scene is at most DxrScene.MaxPlanes
// parallelograms, so a ray is met exactly by testing each plane its mask lets through (no BVH to build), alpha tested as the
// hardware tiers' any-hit is. The reference the other tiers are held to (DxrSelfTest).

#include "DxrScene.hlsli"

bool DxrTrace(float3 o, float3 d, float tMax, uint mask, out uint plane, out float2 uv)
{
    plane = 0;
    uv = 0;
    float best = tMax;
    bool hit = false;
    for (uint i = 0; i < Setup.x; i++)
    {
        if ((DxrMaskOf(i) & mask) == 0)
            continue;
        DxrPlane p = DxrPlaneAt(i);
        float t;
        float2 at;
        if (DxrIntersect(p, o, d, DXR_TMIN, best, t, at) && DxrSolidAt(p, at))
        {
            best = t;
            plane = i;
            uv = at;
            hit = true;
        }
    }

    return hit;
}

bool DxrOccluded(float3 o, float3 d, float tMax, uint mask)
{
    for (uint i = 0; i < Setup.x; i++)
    {
        if ((DxrMaskOf(i) & mask) == 0)
            continue;
        DxrPlane p = DxrPlaneAt(i);
        float t;
        float2 at;
        if (DxrIntersect(p, o, d, DXR_TMIN, tMax, t, at) && DxrSolidAt(p, at))
            return true;
    }

    return false;
}

#include "DxrShade.hlsli"

[numthreads(8, 8, 1)]
void CSDxrCompute(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= Frame.x || id.y >= Frame.y)
        return;
    RWTexture2D<float4> output = HpRwTexture(Views.w);
    output[id.xy] = DxrShadePixel(id.xy);
}
