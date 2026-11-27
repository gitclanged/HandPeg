// ----- On-chip groupshared spatial kernels (Pass 6.0A, D3D12 compositor) -----
//
// Neighbourhood effects read each texel from VRAM once per tile into groupshared memory (16 x 16 tiles plus a halo, or 128-texel lines
// plus a halo for long separable radii) and gather from there, where the pixel-shader passes fetched every tap from the texture:
//   CSBlurTile           box / Gaussian blur, radius <= 8, both directions in one dispatch (two groupshared stages, no intermediate texture)
//   CSBlurLineX/Y        separable box / Gaussian, radius <= 64, one direction per dispatch (128 + 2 x 64 texel lines)
//   CSSharpenTile        unsharp mask (PSSharpen's luma-only formula) with its box blur, radius <= 4, computed on chip
//   CSCornerFeatherTile  rounded corners and edge feather (PSCornerFeather's ramp) in place: tiles wholly inside the band-free interior exit
//                        before touching memory, so a large layer pays only for its edges
// Values are premultiplied RGBA (Common.hlsli's convention); blurs average premultiplied values, which is correct for alpha. Texels are held
// as half4 in groupshared memory (8 bytes; the FP32 variant doubles it): the 32 x 32 tile is 8 KB.
//
// Bindings: b1 HpDraw only. Input SRV, Output UAV (in place for CSCornerFeatherTile: Output is read and written), Width / Height the
// texture's size; Values.x the radius in texels (fractional for box: the outer taps weigh the fraction, as PSBoxBlur); Flags bit 0
// Gaussian (sigma = radius / 2) instead of box; Values.y/z per kernel (documented at each).

#include "Bindless.hlsli"

#define TILE 16
#define HALO 8
#define SPAN (TILE + 2 * HALO)
#define LINE 128
#define LINE_HALO 64
#define LINE_SPAN (LINE + 2 * LINE_HALO)
#define SPATIAL_GAUSSIAN 1

groupshared half4 TileTexels[SPAN * SPAN];
groupshared half4 TileRows[SPAN * TILE];

// The weight of tap k (|k| texels from the centre) for radius r: box with the fractional outer tap, or a Gaussian of sigma r / 2.
float TapWeight(int k, float radius, bool gaussian)
{
    float d = abs((float)k);
    if (gaussian)
    {
        float sigma = max(radius * 0.5, 0.35);
        return d <= ceil(radius) ? exp(-0.5 * d * d / (sigma * sigma)) : 0;
    }

    float whole = floor(radius);
    return d <= whole ? 1 : (d <= whole + 1 ? radius - whole : 0);
}

int2 Clamped(int2 p) { return clamp(p, int2(0, 0), int2((int)HpDraw.Width - 1, (int)HpDraw.Height - 1)); }

[numthreads(TILE, TILE, 1)]
void CSBlurTile(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID)
{
    Texture2D<float4> input = HpTexture(HpDraw.Input);
    int2 origin = int2(group.xy) * TILE - HALO;
    uint flat = thread.y * TILE + thread.x;

    // 32 x 32 texels, four per thread, edge-clamped (LinearClamp's behaviour at the border).
    for (uint i = flat; i < SPAN * SPAN; i += TILE * TILE)
    {
        int2 at = origin + int2(i % SPAN, i / SPAN);
        TileTexels[i] = (half4)input.Load(int3(Clamped(at), 0));
    }

    GroupMemoryBarrierWithGroupSync();

    float radius = clamp(HpDraw.Values.x, 0, HALO);
    bool gaussian = (HpDraw.Flags & SPATIAL_GAUSSIAN) != 0;
    int reach = (int)ceil(radius);

    // Horizontal: every row of the tile and its halo rows, the tile's 16 columns.
    for (uint r = flat; r < SPAN * TILE; r += TILE * TILE)
    {
        uint row = r / TILE, column = r % TILE + HALO;
        float4 sum = 0;
        float total = 0;
        for (int k = -reach; k <= reach; k++)
        {
            float w = TapWeight(k, radius, gaussian);
            sum += (float4)TileTexels[row * SPAN + column + k] * w;
            total += w;
        }

        TileRows[row * TILE + r % TILE] = (half4)(sum / max(total, 1e-5));
    }

    GroupMemoryBarrierWithGroupSync();

    // Vertical, into the output.
    int2 pixel = int2(group.xy) * TILE + int2(thread.xy);
    if (pixel.x >= (int)HpDraw.Width || pixel.y >= (int)HpDraw.Height)
        return;
    float4 sum = 0;
    float total = 0;
    for (int k = -reach; k <= reach; k++)
    {
        float w = TapWeight(k, radius, gaussian);
        sum += (float4)TileRows[(thread.y + HALO + k) * TILE + thread.x] * w;
        total += w;
    }

    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[pixel] = sum / max(total, 1e-5);
}

groupshared half4 LineTexels[LINE_SPAN];

// One direction of a long separable blur: 'along' is (1, 0) or (0, 1); the group covers LINE texels of one row (or column).
void BlurLine(uint3 group, uint thread, int2 along)
{
    Texture2D<float4> input = HpTexture(HpDraw.Input);
    int2 across = int2(along.y, along.x);
    int2 start = along * ((int)group.x * LINE - LINE_HALO) + across * (int)group.y;
    for (uint i = thread; i < LINE_SPAN; i += LINE)
        LineTexels[i] = (half4)input.Load(int3(Clamped(start + along * (int)i), 0));

    GroupMemoryBarrierWithGroupSync();

    int2 pixel = along * ((int)group.x * LINE + (int)thread) + across * (int)group.y;
    if (pixel.x >= (int)HpDraw.Width || pixel.y >= (int)HpDraw.Height)
        return;
    float radius = clamp(HpDraw.Values.x, 0, LINE_HALO);
    bool gaussian = (HpDraw.Flags & SPATIAL_GAUSSIAN) != 0;
    int reach = (int)ceil(radius);
    float4 sum = 0;
    float total = 0;
    for (int k = -reach; k <= reach; k++)
    {
        float w = TapWeight(k, radius, gaussian);
        sum += (float4)LineTexels[(int)thread + LINE_HALO + k] * w;
        total += w;
    }

    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[pixel] = sum / max(total, 1e-5);
}

[numthreads(LINE, 1, 1)]
void CSBlurLineX(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID)
{
    BlurLine(group, thread.x, int2(1, 0));
}

[numthreads(LINE, 1, 1)]
void CSBlurLineY(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID)
{
    BlurLine(group, thread.x, int2(0, 1));
}

static const half3 SpatialLuma709 = half3(0.2126, 0.7152, 0.0722);

// Unsharp mask: Values.x strength (0..1, PSSharpen's P0), Values.y threshold in 8-bit luma levels (PSSharpen's P2), Values.z the box radius
// (texels, <= 4). Only luma changes, as FFmpeg unsharp's la.
[numthreads(TILE, TILE, 1)]
void CSSharpenTile(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID)
{
    Texture2D<float4> input = HpTexture(HpDraw.Input);
    int2 origin = int2(group.xy) * TILE - HALO;
    uint flat = thread.y * TILE + thread.x;
    for (uint i = flat; i < SPAN * SPAN; i += TILE * TILE)
        TileTexels[i] = (half4)input.Load(int3(Clamped(origin + int2(i % SPAN, i / SPAN)), 0));

    GroupMemoryBarrierWithGroupSync();

    int2 pixel = int2(group.xy) * TILE + int2(thread.xy);
    if (pixel.x >= (int)HpDraw.Width || pixel.y >= (int)HpDraw.Height)
        return;
    int reach = (int)clamp(round(HpDraw.Values.z), 1, 4);
    float4 blurred = 0;
    for (int y = -reach; y <= reach; y++)
    {
        for (int x = -reach; x <= reach; x++)
            blurred += (float4)TileTexels[(thread.y + HALO + y) * SPAN + thread.x + HALO + x];
    }

    blurred /= (2 * reach + 1) * (2 * reach + 1);
    half4 c = TileTexels[(thread.y + HALO) * SPAN + thread.x + HALO];
    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    float strength = saturate(HpDraw.Values.x);
    if (strength < 0.005 || c.a <= 1e-5)
    {
        output[pixel] = (float4)c;
        return;
    }

    half3 s = c.rgb / c.a;
    half3 b = blurred.a > 1e-5 ? (half3)(blurred.rgb / blurred.a) : (half3)0;
    half d = dot(s - b, SpatialLuma709);
    float threshold = HpDraw.Values.y;
    half knee = threshold >= 0.5 ? (half)saturate((abs((float)d) * 219 - threshold + 1) / 2) : (half)1;
    half3 sharpened = saturate(s + d * (half)(2 * strength) * knee);
    output[pixel] = float4((float3)(sharpened * c.a), (float)c.a);
}

// Rounded corners and edge feather (PSCornerFeather's formula): Values.x the corner radius (texels), Values.y the feather ramp (texels, 0
// none). The coverage of pixel p, 1 inside the band-free interior.
float FeatherKeep(float2 p, float2 size, out float radius)
{
    float limit = max(floor(min(size.x, size.y) / 2) - 1, 1);
    float corner = min(HpDraw.Values.x, limit), feather = min(HpDraw.Values.y, limit);
    radius = max(corner, feather);
    if (radius <= 0)
        return 1;
    float2 beyond = max(radius - p, 0) + max(p - (size - 1 - radius), 0);
    return saturate((radius + 0.5 - length(beyond)) / max(feather, 1));
}

// In place (typed UAV loads of RGBA16F, D3D12_FEATURE_DATA_D3D12_OPTIONS.TypedUAVLoadAdditionalFormats): a tile whose every pixel is
// farther than the radius from each edge has nothing to change and exits whole, so a large layer pays only for its edges.
[numthreads(TILE, TILE, 1)]
void CSCornerFeatherTile(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID)
{
    float2 size = float2(HpDraw.Width, HpDraw.Height);
    float radius;
    FeatherKeep(float2(0, 0), size, radius);
    if (radius <= 0)
        return;

    // The tile's pixel-centre bounds against the band of width 'radius' along each edge.
    float2 low = (float2)(group.xy * TILE), high = low + (TILE - 1);
    if (low.x > radius && low.y > radius && high.x < size.x - 1 - radius && high.y < size.y - 1 - radius)
        return;

    uint2 pixel = group.xy * TILE + thread.xy;
    if (pixel.x >= HpDraw.Width || pixel.y >= HpDraw.Height)
        return;
    float keep = FeatherKeep((float2)pixel, size, radius);
    if (keep >= 1)
        return;
    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[pixel] = output[pixel] * keep;
}

// The same into a second texture (devices without typed UAV loads of RGBA16F): every pixel is written.
[numthreads(TILE, TILE, 1)]
void CSCornerFeatherCopy(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= HpDraw.Width || id.y >= HpDraw.Height)
        return;
    float radius;
    float keep = FeatherKeep((float2)id.xy, float2(HpDraw.Width, HpDraw.Height), radius);
    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[id.xy] = HpTexture(HpDraw.Input).Load(int3(id.xy, 0)) * keep;
}
