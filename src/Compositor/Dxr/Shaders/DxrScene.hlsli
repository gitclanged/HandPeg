// ----- The raytraced 2.5D scene (Pass 6.0A, lane L4): shared by the three tiers and the Opacity Micromap baker -----
//
// Mirrors src\Compositor\Dxr\DxrScene.cs (DxrPlane, DxrConstants) and DxrReference.cs (the CPU reference) line for line: the same
// planes, the same sample sequence, the same alpha test, so DXR 1.2 (DxrSer.hlsl), DXR 1.1 RayQuery (DxrRayQuery.hlsl) and the pure
// compute fallback (DxrCompute.hlsl) draw the same pixels. World space is the canvas in pixels: x right, y down, z away from the eye;
// the canvas (the composite so far) is plane 0 at z = 0, the eye sits on the canvas's centre line at z = -focal, so the primary ray of
// pixel p meets the canvas exactly at p. A plane is a parallelogram: Origin is UV (0, 0), AxisU and AxisV run to UV (1, 0) and (0, 1).

#ifndef HANDPEG_DXR_SCENE_HLSLI
#define HANDPEG_DXR_SCENE_HLSLI

#include "Bindless.hlsli"

// Effect kinds (DxrEffectKind).
#define DXR_SHADOW              0
#define DXR_REFLECT             1
#define DXR_REFRACT             2
#define DXR_VOLUME              3

// Instance masks of one pass (DxrScene.MaskOf): the effect's own plane, and every other plane (the canvas included).
#define DXR_MASK_SELF           0x02
#define DXR_MASK_OTHERS         0x01

// DxrPlane.Flags.
#define DXR_PLANE_OPAQUE        1
#define DXR_PLANE_CANVAS        2

#define DXR_TMIN                0.001f
#define DXR_TMAX                1e30f
#define DXR_PI                  3.14159265f

struct DxrPlane
{
    float3 Origin;
    uint Texture;     // heap SRV: premultiplied linear RGBA
    float3 AxisU;
    float Opacity;
    float3 AxisV;
    float AlphaCut;   // the alpha test: texel alpha x Opacity at or above it is solid
    uint Width;       // the texture's size in texels
    uint Height;
    uint Flags;
    uint Spare;
};

cbuffer DxrConstants : register(b0)
{
    float4 Camera;      // xyz the eye
    float4 Light;       // xyz the light, w the area light's radius
    float4 LightColor;  // rgb linear colour, w falloff distance
    float4 Shape;       // x strength, y roughness, z IOR (refract) or density (volume), w thickness (refract) or medium depth (volume)
    float4 Extra;       // x Fresnel F0 (reflect), y picture mix (refract), z phase anisotropy g (volume), w ray bias
    uint4 Setup;        // x plane count, y effect plane, z samples, w effect kind
    uint4 Views;        // x planes (StructuredBuffer SRV), y TLAS SRV, z backdrop SRV, w output UAV
    uint4 Frame;        // x width, y height, z seed
};

DxrPlane DxrPlaneAt(uint index)
{
    StructuredBuffer<DxrPlane> planes = ResourceDescriptorHeap[Views.x];
    return planes[index];
}

uint DxrMaskOf(uint plane) { return plane == Setup.y ? DXR_MASK_SELF : DXR_MASK_OTHERS; }

// ----- Sampling (DxrReference.Hash, Sample) -----

// lowbias32 (Wellons): a full-avalanche 32-bit hash.
uint DxrHash(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

uint DxrPixelSeed(uint2 pixel) { return DxrHash(pixel.x ^ DxrHash(pixel.y ^ DxrHash(Frame.z))); }

// Hammersley point i of n, rotated per pixel (Cranley-Patterson): stratified, the same on every tier.
float2 DxrSample(uint i, uint n, uint seed)
{
    float2 s = float2((i + 0.5f) / n, reversebits(i) * 2.3283064365386963e-10f);
    float2 shift = float2(seed & 0xffffu, seed >> 16) * (1.0f / 65536.0f);
    return frac(s + shift);
}

// ----- Geometry -----

// The ray against plane p's parallelogram: t in (tMin, tMax) and its UV.
bool DxrIntersect(DxrPlane p, float3 o, float3 d, float tMin, float tMax, out float t, out float2 uv)
{
    t = -1;
    uv = 0;
    float3 n = cross(p.AxisU, p.AxisV);
    float facing = dot(n, d);
    if (abs(facing) < 1e-12f)
        return false;
    t = dot(n, p.Origin - o) / facing;
    if (!(t > tMin && t < tMax))
        return false;
    float3 x = o + d * t - p.Origin;
    float uu = dot(p.AxisU, p.AxisU), uw = dot(p.AxisU, p.AxisV), ww = dot(p.AxisV, p.AxisV);
    float xu = dot(x, p.AxisU), xw = dot(x, p.AxisV);
    float det = uu * ww - uw * uw;
    uv = float2(ww * xu - uw * xw, uu * xw - uw * xu) / det;
    return uv.x >= 0 && uv.y >= 0 && uv.x <= 1 && uv.y <= 1;
}

// A hit triangle's UV: the BLAS's unit quad is two triangles, (0,0)(1,0)(0,1) and (1,1)(0,1)(1,0) (DxrAccelerationStructures.UnitQuad).
float2 DxrQuadUv(uint primitive, float2 barycentrics) { return primitive == 0 ? barycentrics : 1 - barycentrics; }

int2 DxrTexelOf(DxrPlane p, float2 uv)
{
    int2 size = int2(p.Width, p.Height);
    return clamp(int2(floor(uv * float2(size))), int2(0, 0), size - 1);
}

// The plane's premultiplied colour at uv (point sampled), its opacity applied.
float4 DxrTexel(DxrPlane p, float2 uv) { return HpTexture(p.Texture).Load(int3(DxrTexelOf(p, uv), 0)) * p.Opacity; }

bool DxrSolidAt(DxrPlane p, float2 uv) { return (p.Flags & DXR_PLANE_OPAQUE) != 0 || DxrTexel(p, uv).a >= p.AlphaCut; }

// ----- Opacity Micromaps (DxrOmmBaker.cs): the bird curve of the D3D12 / Vulkan micromap specification -----

uint DxrEvenBits(uint x)
{
    x &= 0x55555555u;
    x = (x | (x >> 1)) & 0x33333333u;
    x = (x | (x >> 2)) & 0x0f0f0f0fu;
    x = (x | (x >> 4)) & 0x00ff00ffu;
    x = (x | (x >> 8)) & 0x0000ffffu;
    return x;
}

uint DxrPrefixEor(uint x)
{
    x ^= x >> 1;
    x ^= x >> 2;
    x ^= x >> 4;
    x ^= x >> 8;
    return x;
}

// Micro-triangle index to its three barycentric vertices (u weighs vertex 1, v vertex 2), at subdivision level.
void DxrMicroTriangle(uint index, uint level, out float2 b0, out float2 b1, out float2 b2)
{
    if (level == 0)
    {
        b0 = float2(0, 0);
        b1 = float2(1, 0);
        b2 = float2(0, 1);
        return;
    }

    uint e0 = DxrEvenBits(index);
    uint e1 = DxrEvenBits(index >> 1);
    uint fx = DxrPrefixEor(e0);
    uint fy = DxrPrefixEor(e0 & ~e1);
    uint t = fy ^ e1;
    uint mask = (1u << level) - 1;
    uint iu = ((fx & ~t) | (e0 & ~t) | (~e0 & ~fx & t)) & mask;
    uint iv = (fy ^ e0) & mask;
    uint iw = ((~fx & ~t) | (e0 & ~t) | (~e0 & fx & t)) & mask;
    bool upright = ((iu ^ iv ^ iw) & 1) != 0;
    if (!upright)
    {
        iu++;
        iv++;
    }

    float step = 1.0f / (1u << level);
    float du = upright ? step : -step;
    float2 at = float2(iu, iv) * step;
    b0 = at;
    b1 = at + float2(du, 0);
    b2 = at + float2(0, du);
}

// The 4-state OMM state of micro-triangle index of triangle (0 or 1) of a plane whose alpha is the texture: 0 transparent, 1 opaque,
// 3 unknown (any-hit decides). Conservative: every texel the micro-triangle can reach, one texel of slack round it, must agree.
uint DxrMicroState(Texture2D<float4> alpha, uint tri, uint index, uint level, int2 size, float opacity, float cut)
{
    float2 b0, b1, b2;
    DxrMicroTriangle(index, level, b0, b1, b2);
    float2 u0 = tri == 0 ? b0 : 1 - b0;
    float2 u1 = tri == 0 ? b1 : 1 - b1;
    float2 u2 = tri == 0 ? b2 : 1 - b2;
    float2 lo = min(u0, min(u1, u2)) * float2(size);
    float2 hi = max(u0, max(u1, u2)) * float2(size);
    int2 first = clamp(int2(floor(lo)) - 1, int2(0, 0), size - 1);
    int2 last = clamp(int2(floor(hi)) + 1, int2(0, 0), size - 1);
    bool solid = false, clear = false;
    for (int y = first.y; y <= last.y; y++)
    {
        for (int x = first.x; x <= last.x; x++)
        {
            bool on = alpha.Load(int3(x, y, 0)).a * opacity >= cut;
            solid = solid || on;
            clear = clear || !on;
        }
    }

    return solid && clear ? 3u : solid ? 1u : 0u;
}

#endif
