// ----- GPU strip-atlas tile blit & box-downsample kernel (Pass 6.1.1 DX12 Turbo) -----
//
// Packs N decoded/composited thumbnail frames directly into one GPU atlas texture (R8G8B8A8_UNORM UAV, guaranteed on
// all FL11.0+ D3D12 devices and WARP), optionally box-filtering by integer factor and swizzling BGRA so a single
// GPU->CPU readback produces WPF Bgr32 strip/sheet bytes with zero CPU shrink and 1 sync instead of N.

#include "Bindless.hlsli"

[numthreads(8, 8, 1)]
void CSStripAtlasBlit(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= HpDraw.Width || id.y >= HpDraw.Height)
        return;

    Texture2D<float4> src = HpTexture(HpDraw.Input);
    RWTexture2D<float4> dst = HpRwTexture(HpDraw.Output);

    uint dstX = HpDraw.More.x + id.x;
    uint dstY = HpDraw.More.y + id.y;
    uint srcW = max(HpDraw.More.z, 1u);
    uint srcH = max(HpDraw.More.w, 1u);
    uint factor = max((uint)HpDraw.Values.x, 1u);

    float4 color;
    if (factor > 1u && srcW >= HpDraw.Width * factor && srcH >= HpDraw.Height * factor)
    {
        // Exact integer box-filter downsample (matches GpuFilmstrips.Shrink on the GPU).
        float4 sum = 0.0;
        uint baseX = id.x * factor;
        uint baseY = id.y * factor;
        for (uint dy = 0u; dy < factor; dy++)
        {
            for (uint dx = 0u; dx < factor; dx++)
                sum += src.Load(int3(min(baseX + dx, srcW - 1u), min(baseY + dy, srcH - 1u), 0));
        }

        color = sum / (float)(factor * factor);
    }
    else if (srcW == HpDraw.Width && srcH == HpDraw.Height)
    {
        color = src.Load(int3(id.x, id.y, 0));
    }
    else
    {
        float2 uv = (float2(id.xy) + 0.5) / float2(max(HpDraw.Width, 1u), max(HpDraw.Height, 1u));
        color = src.SampleLevel(HpLinearClamp, uv, 0.0);
    }

    color = saturate(color);
    if ((HpDraw.Flags & 2u) != 0u)
        color.a = 1.0;
    if ((HpDraw.Flags & 1u) != 0u)
        color = color.bgra;

    dst[uint2(dstX, dstY)] = color;
}
