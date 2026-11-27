// ----- The four raytraced 2.5D effects (Pass 6.0A, lane L4), written once for every tier -----
//
// The including file defines, before this header, how a ray meets the scene:
//   bool DxrTrace(float3 o, float3 d, float tMax, uint mask, out uint plane, out float2 uv)   nearest solid hit
//   bool DxrOccluded(float3 o, float3 d, float tMax, uint mask)                                any solid hit
// DxrReference.cs is this file in C#, statement for statement. Every result is premultiplied linear RGBA.

#ifndef HANDPEG_DXR_SHADE_HLSLI
#define HANDPEG_DXR_SHADE_HLSLI

// An orthonormal basis round n (Duff et al. 2017).
void DxrBasis(float3 n, out float3 t, out float3 b)
{
    float s = n.z >= 0 ? 1.0f : -1.0f;
    float a = -1.0f / (s + n.z);
    float c = n.x * n.y * a;
    t = float3(1.0f + s * n.x * n.x * a, s * c, -s * n.x);
    b = float3(c, s + n.y * n.y * a, -n.y);
}

// A direction in the cone of half-angle acos(cosMax) round axis, uniform over its solid angle.
float3 DxrCone(float3 axis, float2 s, float cosMax)
{
    float cosT = 1 - s.x * (1 - cosMax);
    float sinT = sqrt(saturate(1 - cosT * cosT));
    float phi = 2 * DXR_PI * s.y;
    float3 t, b;
    DxrBasis(axis, t, b);
    return normalize(t * (sinT * cos(phi)) + b * (sinT * sin(phi)) + axis * cosT);
}

float DxrSchlick(float f0, float cosI) { return f0 + (1 - f0) * pow(1 - cosI, 5); }

// The light a ray brings back: the premultiplied colour of the solid plane it meets first, transparent black on a miss.
float4 DxrGather(float3 o, float3 d)
{
    uint plane;
    float2 uv;
    return DxrTrace(o, d, DXR_TMAX, DXR_MASK_OTHERS, plane, uv) ? DxrTexel(DxrPlaneAt(plane), uv) : float4(0, 0, 0, 0);
}

// Additive light keeps premultiplied alpha valid: alpha rises to cover what was added.
float4 DxrAdd(float4 base, float3 add)
{
    float3 rgb = base.rgb + add;
    return float4(rgb, saturate(max(base.a, max(rgb.r, max(rgb.g, rgb.b)))));
}

float4 DxrShadePixel(uint2 pixel)
{
    Texture2D<float4> backdrop = HpTexture(Views.z);
    float4 base = backdrop.Load(int3(pixel, 0));
    uint n = max(Setup.z, 1u);
    uint seed = DxrPixelSeed(pixel);
    float3 eye = Camera.xyz;
    float3 d = normalize(float3(float2(pixel) + 0.5f, 0) - eye);
    uint kind = Setup.w;

    if (kind == DXR_SHADOW)
    {
        // Soft area shadow on the canvas: the share of the disc light the effect's plane hides from this point.
        float3 x = float3(float2(pixel) + 0.5f, 0);
        uint hidden = 0;
        for (uint i = 0; i < n; i++)
        {
            float2 s = DxrSample(i, n, seed);
            float r = sqrt(s.x) * Light.w;
            float phi = 2 * DXR_PI * s.y;
            float3 toLight = Light.xyz + float3(r * cos(phi), r * sin(phi), 0) - x;
            float dist = length(toLight);
            if (dist > 0 && DxrOccluded(x, toLight / dist, dist, DXR_MASK_SELF))
                hidden++;
        }

        float shadow = saturate(Shape.x * hidden / n);
        return float4(base.rgb * (1 - shadow), base.a);
    }

    if (kind == DXR_VOLUME)
    {
        // Light shafts: in-scattering along the eye ray through a medium of depth Shape.w in front of the canvas, the effect's plane
        // shading the light (Henyey-Greenstein phase, scaled so an isotropic medium scatters 1).
        float tCanvas = -eye.z / d.z;
        float tStart = clamp((-Shape.w - eye.z) / d.z, 0.0f, tCanvas);
        float span = tCanvas - tStart;
        float jitter = (seed & 0xffffu) * (1.0f / 65536.0f);
        float g = Extra.z;
        float sum = 0;
        for (uint i = 0; i < n; i++)
        {
            float3 p = eye + d * (tStart + (i + jitter) * span / n);
            float3 toLight = Light.xyz - p;
            float dist = length(toLight);
            if (dist <= 0)
                continue;
            float3 l = toLight / dist;
            if (DxrOccluded(p, l, dist, DXR_MASK_SELF))
                continue;
            float phase = (1 - g * g) / pow(max(1 + g * g - 2 * g * dot(d, l), 1e-4f), 1.5f);
            float fall = dist / max(LightColor.w, 1e-3f);
            sum += phase / (1 + fall * fall);
        }

        return DxrAdd(base, LightColor.rgb * (Shape.x * Shape.z * sum / n));
    }

    // Reflections and refraction: what the eye ray meets on the effect's own plane.
    DxrPlane e = DxrPlaneAt(Setup.y);
    float t;
    float2 uv;
    if (!DxrIntersect(e, eye, d, 0, DXR_TMAX, t, uv))
        return base;
    float4 own = DxrTexel(e, uv);
    if (own.a <= 0)
        return base;
    float3 normal = normalize(cross(e.AxisU, e.AxisV));
    normal = dot(normal, d) > 0 ? -normal : normal;
    float3 x = eye + d * t;
    float cosI = saturate(-dot(d, normal));
    float4 sum = 0;

    if (kind == DXR_REFLECT)
    {
        // Glossy to mirror: a cone round the mirror direction as wide as the roughness, weighted by Schlick's Fresnel.
        float3 mirror = reflect(d, normal);
        float cosMax = cos(Shape.y * (DXR_PI / 4));
        float3 from = x + normal * Extra.w;
        for (uint i = 0; i < n; i++)
        {
            float3 r = DxrCone(mirror, DxrSample(i, n, seed), cosMax);
            sum += DxrGather(from, dot(r, normal) > 0 ? r : mirror);
        }

        float k = Shape.x * DxrSchlick(Extra.x, cosI) * own.a;
        return DxrAdd(base, sum.rgb * (k / n));
    }

    // Refractive glass: a slab of Shape.w pixels and IOR Shape.z. Snell's law bends the ray in; it leaves parallel to how it came,
    // shifted by the slab, then frosts into a cone as wide as the roughness.
    float ior = max(Shape.z, 1.0f);
    float3 inside = refract(d, normal, 1 / ior);
    if (dot(inside, inside) <= 0)
        inside = d;
    // The slab never reaches through the canvas: a ray still inside it at the picture leaves there.
    float travel = Shape.w / max(-dot(inside, normal), 1e-4f);
    if (inside.z > 1e-6f)
        travel = min(travel, max(-x.z / inside.z - Extra.w, 0.0f));
    float3 exitAt = x + inside * travel;
    float cosMax = cos(Shape.y * (DXR_PI / 8));
    if (inside.z > 1e-6f && abs(x.z) <= inside.z * Extra.w)
    {
        // A coplanar exit (a flat clip with no lift, within the ray bias of the picture): every ray would start on the canvas inside
        // TMin and miss it. What they would all meet is the backdrop under the exit: sampled directly.
        uint bw, bh;
        backdrop.GetDimensions(bw, bh);
        sum = backdrop.Load(int3(clamp(int2(floor(exitAt.xy)), int2(0, 0), int2(bw, bh) - 1), 0)) * (float)n;
    }
    else
    {
        for (uint i = 0; i < n; i++)
            sum += DxrGather(exitAt, DxrCone(d, DxrSample(i, n, seed), cosMax));
    }
    float f0 = (ior - 1) / (ior + 1);
    float transmit = 1 - DxrSchlick(f0 * f0, cosI);
    float3 picture = own.rgb / max(own.a, 1e-4f);
    float3 glass = sum.rgb * (transmit * (1 - Extra.y) / n) + picture * Extra.y;
    float a = own.a;
    return float4(base.rgb * (1 - a) + glass * a, base.a * (1 - a) + a);
}

#endif
