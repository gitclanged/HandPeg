// ----- GPU-driven sparse 16 x 16 tile culling (ExecuteIndirect) for HUD cutouts, masks and text (Pass 6.0A) -----
//
// A cutout, mask or caption layer is mostly transparent: compositing it over the whole of its box spends most threads on alpha 0.
//   CSTileClassify  one group per 16 x 16 tile of the layer's texture: any texel with a channel above the threshold (alpha, or the light of a
//                   glow beyond the shape) appends the tile to a list
//                   and raises the indirect dispatch's group count (D3D12_DISPATCH_ARGUMENTS at byte 0 of the list buffer)
//   CSTileOver      dispatched by ExecuteIndirect with one group per listed tile: premultiplied over of the layer onto the canvas at an
//                   integer offset (a 1:1 unrotated placement; transformed layers take the graphics quad path)
// The CPU never reads the count back: the GPU decides how much work the second pass does.
//
// Two raw buffers (RWByteAddressBuffer): the arguments (D3D12_DISPATCH_ARGUMENTS: X the tile count, Y 1, Z 1; the host writes 0, 1, 1
// before the classify pass, then moves it to INDIRECT_ARGUMENT for ExecuteIndirect) and the tile list (one uint per tile, x | y << 16).
// CSTileOver reads the canvas back through a typed UAV load of RGBA16F (TypedUAVLoadAdditionalFormats): the host uses this path only where
// the device has it.
// Bindings: b1 HpDraw: Input the layer SRV, Output the canvas UAV (CSTileOver), Aux the list buffer UAV, Width / Height the layer.s size,
// Values.x the alpha threshold (CSTileClassify), Values.y the opacity (CSTileOver), More.x the arguments buffer UAV (CSTileClassify),
// More.yz the canvas offset (signed) and More.w the canvas size, x | y << 16 (CSTileOver).

#include "Bindless.hlsli"

#define CULL_TILE 16

groupshared uint TileOccupied;

[numthreads(CULL_TILE, CULL_TILE, 1)]
void CSTileClassify(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID, uint index : SV_GroupIndex)
{
    if (index == 0)
        TileOccupied = 0;
    GroupMemoryBarrierWithGroupSync();

    uint2 pixel = group.xy * CULL_TILE + thread.xy;
    // Any channel above the threshold: premultiplied light with no coverage (a glow or rim beyond the shape: rgb > 0, alpha 0) is drawn too.
    float4 texel = pixel.x < HpDraw.Width && pixel.y < HpDraw.Height ? HpTexture(HpDraw.Input).Load(int3(pixel, 0)) : float4(0, 0, 0, 0);
    if (max(max(texel.r, texel.g), max(texel.b, texel.a)) > HpDraw.Values.x)
        InterlockedOr(TileOccupied, 1u);
    GroupMemoryBarrierWithGroupSync();

    if (index != 0 || TileOccupied == 0)
        return;
    RWByteAddressBuffer arguments = ResourceDescriptorHeap[HpDraw.More.x];
    RWByteAddressBuffer list = ResourceDescriptorHeap[HpDraw.Aux];
    uint slot;
    arguments.InterlockedAdd(0, 1, slot);
    list.Store(slot * 4, group.x | (group.y << 16));
}

[numthreads(CULL_TILE, CULL_TILE, 1)]
void CSTileOver(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID)
{
    RWByteAddressBuffer list = ResourceDescriptorHeap[HpDraw.Aux];
    uint packed = list.Load(group.x * 4);
    uint2 tile = uint2(packed & 0xFFFFu, packed >> 16);
    uint2 pixel = tile * CULL_TILE + thread.xy;
    if (pixel.x >= HpDraw.Width || pixel.y >= HpDraw.Height)
        return;
    int2 at = int2(pixel) + int2(HpDraw.More.yz);
    int2 canvasSize = int2(HpDraw.More.w & 0xFFFFu, HpDraw.More.w >> 16);
    if (at.x < 0 || at.y < 0 || at.x >= canvasSize.x || at.y >= canvasSize.y)
        return;
    half4 source = (half4)HpTexture(HpDraw.Input).Load(int3(pixel, 0)) * (half)saturate(HpDraw.Values.y);
    if (all(source <= (half)0))
        return;
    RWTexture2D<float4> canvas = HpRwTexture(HpDraw.Output);
    half4 under = (half4)canvas[at];
    canvas[at] = (float4)(source + under * (1 - source.a));
}
