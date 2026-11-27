// hp:model 6.9
// hp:hlsl 2021
// ----- Raytraced 2.5D effects, tier 1: DXR 1.2 with Opacity Micromaps and Shader Execution Reordering (Pass 6.0A, lane L4) -----
//
// D3D12_RAYTRACING_TIER_1_2 and Shader Model 6.9: a raytracing pipeline (DxrPipeline) whose ray generation traces with
// dx::HitObject and regroups threads by what they hit (dx::MaybeReorderThread) before shading, so rough reflections, frosted
// refraction and shafts stop diverging inside a wave. Alpha-masked planes carry 4-state OMMs (DxrOmmBaker): the hardware settles
// every micro-triangle that is all solid or all clear, and only the unknown ones reach DxrSerAnyHit.

#include "DxrScene.hlsli"

struct [raypayload] DxrPayload
{
    uint Unused : read(caller) : write(caller);
};

RayDesc DxrRay(float3 o, float3 d, float tMax)
{
    RayDesc ray;
    ray.Origin = o;
    ray.Direction = d;
    ray.TMin = DXR_TMIN;
    ray.TMax = tMax;
    return ray;
}

bool DxrTrace(float3 o, float3 d, float tMax, uint mask, out uint plane, out float2 uv)
{
    RaytracingAccelerationStructure scene = ResourceDescriptorHeap[Views.y];
    DxrPayload payload = (DxrPayload)0;
    dx::HitObject hit = dx::HitObject::TraceRay(scene, RAY_FLAG_SKIP_CLOSEST_HIT_SHADER, mask, 0, 1, 0, DxrRay(o, d, tMax), payload);
    dx::MaybeReorderThread(hit);
    plane = 0;
    uv = 0;
    if (!hit.IsHit())
        return false;
    BuiltInTriangleIntersectionAttributes attributes;
    hit.GetAttributes(attributes);
    plane = hit.GetInstanceID();
    uv = DxrQuadUv(hit.GetPrimitiveIndex(), attributes.barycentrics);
    return true;
}

bool DxrOccluded(float3 o, float3 d, float tMax, uint mask)
{
    RaytracingAccelerationStructure scene = ResourceDescriptorHeap[Views.y];
    DxrPayload payload = (DxrPayload)0;
    dx::HitObject hit = dx::HitObject::TraceRay(scene, RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_CLOSEST_HIT_SHADER, mask, 0, 1, 0,
        DxrRay(o, d, tMax), payload);
    // Visibility samples (volumetric light's shafts, soft shadows) diverge on hit vs. miss: regroup threads by the outcome before the
    // march accumulates, as DxrTrace does before shading.
    dx::MaybeReorderThread(hit);
    return hit.IsHit();
}

#include "DxrShade.hlsli"

[shader("raygeneration")]
void DxrSerRayGen()
{
    uint2 pixel = DispatchRaysIndex().xy;
    if (pixel.x >= Frame.x || pixel.y >= Frame.y)
        return;
    RWTexture2D<float4> output = HpRwTexture(Views.w);
    output[pixel] = DxrShadePixel(pixel);
}

[shader("anyhit")]
void DxrSerAnyHit(inout DxrPayload payload, in BuiltInTriangleIntersectionAttributes attributes)
{
    if (!DxrSolidAt(DxrPlaneAt(InstanceID()), DxrQuadUv(PrimitiveIndex(), attributes.barycentrics)))
        IgnoreHit();
}

[shader("miss")]
void DxrSerMiss(inout DxrPayload payload)
{
}
