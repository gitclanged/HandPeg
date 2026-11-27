// ----- Raytraced 2.5D effects, tier 2: DXR 1.1 inline RayQuery from compute (Pass 6.0A, lane L4) -----
//
// D3D12_RAYTRACING_TIER_1_1 devices: rays traverse the pass's TLAS (DxrAccelerationStructures) inline; a non-opaque candidate is
// alpha tested in the Proceed loop, exactly as DxrCompute tests a plane and DxrSer's any-hit does.

#include "DxrScene.hlsli"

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
    RayQuery<RAY_FLAG_NONE> query;
    query.TraceRayInline(scene, RAY_FLAG_NONE, mask, DxrRay(o, d, tMax));
    while (query.Proceed())
    {
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE
            && DxrSolidAt(DxrPlaneAt(query.CandidateInstanceID()), DxrQuadUv(query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics())))
            query.CommitNonOpaqueTriangleHit();
    }

    plane = 0;
    uv = 0;
    if (query.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
        return false;
    plane = query.CommittedInstanceID();
    uv = DxrQuadUv(query.CommittedPrimitiveIndex(), query.CommittedTriangleBarycentrics());
    return true;
}

bool DxrOccluded(float3 o, float3 d, float tMax, uint mask)
{
    RaytracingAccelerationStructure scene = ResourceDescriptorHeap[Views.y];
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> query;
    query.TraceRayInline(scene, RAY_FLAG_NONE, mask, DxrRay(o, d, tMax));
    while (query.Proceed())
    {
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE
            && DxrSolidAt(DxrPlaneAt(query.CandidateInstanceID()), DxrQuadUv(query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics())))
            query.CommitNonOpaqueTriangleHit();
    }

    return query.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
}

#include "DxrShade.hlsli"

[numthreads(8, 8, 1)]
void CSDxrRayQuery(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= Frame.x || id.y >= Frame.y)
        return;
    RWTexture2D<float4> output = HpRwTexture(Views.w);
    output[id.xy] = DxrShadePixel(id.xy);
}
