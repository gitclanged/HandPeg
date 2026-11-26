// ----- Video Scopes on the async compute queue (Pass 6.0A): histogram, Luma Waveform, RGB Parade and Vectorscope in one dispatch -----
//
// Reads a decoded or composited frame (any float4 SRV: BGRA8, RGBA16F) where it already sits in GENERIC_READ (Dx12Usage.SharedRead), so
// the graphics queue keeps compositing it while this runs, and counts into one R32_UINT table of 256 columns whose rows mirror
// Services\VideoScopes.cs (ScopeCounts): histogram 0-3 [channel, level], Luma Waveform 4-387 [column, level], RGB Parade 388-771
// [channel * 128 + column, level], Vectorscope 772-1027 [x, y], stats 1028 (pixels counted). Levels are the CPU scopes' exactly: 8-bit
// values, integer BT.709 luma (13933 R + 46871 G + 4732 B + 32768) >> 16, the same column spread for narrow frames.
//
// Lock-free and atomic-light with Shader Model 6 wave intrinsics: lanes that hit the same cell are found with WaveMatch and add
// their count in one InterlockedAdd (WaveMatch: a flat frame makes one atomic per wave, not one per pixel); the histogram counts into
// groupshared memory first, WaveActiveBitOr gathers which 8-level bands each wave touched so the flush skips empty bands, and
// WaveActiveSum counts the pixels.
//
// HpDraw: Input = the frame's SRV, Output = the table's UAV, Width/Height = the frame, Flags = ScopeSet bits (1 histogram, 2 waveform,
// 4 parade, 8 vectorscope) | 16 when the input is linear light (encoded to sRGB first, as the paused capture is) | 32 one atomic per pixel
// (the fallback when the self-test finds the wave path miscounting) | 64 the self-test's procedural picture instead of the input.

#include "Bindless.hlsli"

#define SCOPE_LEVELS        256
#define SCOPE_WAVE_COLUMNS  384
#define SCOPE_PARADE_COLUMNS 128
#define SCOPE_HISTOGRAM_ROW 0
#define SCOPE_WAVEFORM_ROW  4
#define SCOPE_PARADE_ROW    388
#define SCOPE_VECTOR_ROW    772
#define SCOPE_STATS_ROW     1028
#define SCOPE_ROWS          1029

#define SCOPE_HISTOGRAM     1
#define SCOPE_WAVEFORM      2
#define SCOPE_PARADE        4
#define SCOPE_VECTORSCOPE   8
#define SCOPE_LINEAR_INPUT  16
#define SCOPE_PLAIN_ATOMICS 32
#define SCOPE_PROCEDURAL    64

groupshared uint ScopeBins[4 * SCOPE_LEVELS];
groupshared uint ScopeBands[4];
groupshared uint ScopePixels;

RWTexture2D<uint> ScopeTable() { return ResourceDescriptorHeap[NonUniformResourceIndex(HpDraw.Output)]; }

// The lanes of the wave that hold the same key (WaveMatch, Shader Model 6.5; up to 128 lanes): how many, and whether this lane is the
// lowest of them, the one that adds for all. Loop-free: a waterfall (WaveReadLaneFirst in a loop until every lane is served) relies on
// lanes leaving the loop being inactive for the next iteration's wave ops, which a driver need not honour (one lumped every 8 x 8 group
// into one bin); WaveMatch has no such dependence.
uint WaveShare(uint key, out bool adder)
{
    uint4 same = WaveMatch(key);
    uint lane = WaveGetLaneIndex();
    uint first = same.x != 0 ? firstbitlow(same.x) : same.y != 0 ? 32 + firstbitlow(same.y) : same.z != 0 ? 64 + firstbitlow(same.z) : 96 + firstbitlow(same.w);
    adder = lane == first;
    return countbits(same.x) + countbits(same.y) + countbits(same.z) + countbits(same.w);
}

// Adds one per active lane at table cell (column, row): one atomic per distinct cell in the wave (one per pixel with SCOPE_PLAIN_ATOMICS).
void WaveAddTable(RWTexture2D<uint> table, uint column, uint row)
{
    if ((HpDraw.Flags & SCOPE_PLAIN_ATOMICS) != 0)
    {
        InterlockedAdd(table[uint2(column, row)], 1);
        return;
    }

    bool adder;
    uint lanes = WaveShare(row * SCOPE_LEVELS + column, adder);
    if (adder)
        InterlockedAdd(table[uint2(column, row)], lanes);
}

// The same for a groupshared histogram bin.
void WaveAddBin(uint bin)
{
    if ((HpDraw.Flags & SCOPE_PLAIN_ATOMICS) != 0)
    {
        InterlockedAdd(ScopeBins[bin], 1);
        return;
    }

    bool adder;
    uint lanes = WaveShare(bin, adder);
    if (adder)
        InterlockedAdd(ScopeBins[bin], lanes);
}

float3 ScopeEncodeSrgb(float3 linearLight)
{
    float3 c = saturate(linearLight);
    return c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1.0 / 2.4) - 0.055;
}

// floor(numerator / denominator) for a positive denominator.
int ScopeFloorDiv(int numerator, int denominator)
{
    return numerator >= 0 ? numerator / denominator : -((-numerator + denominator - 1) / denominator);
}

// The Vectorscope cell of an 8-bit colour, in exact integers: x = floor(128 + Cb * 240), y = floor(128 - Cr * 240), Cb = (B - Y) / 1.8556,
// Cr = (R - Y) / 1.5748 (VideoScopes.Chroma and VectorscopeCell; reach 120 = 128 - the 8-pixel margin), clamped to the square.
uint2 ScopeVectorCell(int r, int g, int b)
{
    int luma = 2126 * r + 7152 * g + 722 * b; // Y * 10000 * 255
    int x = 128 + ScopeFloorDiv((10000 * b - luma) * 240, 255 * 18556);
    int y = 128 + ScopeFloorDiv(-(10000 * r - luma) * 240, 255 * 15748);
    return uint2(clamp(x, 0, 255), clamp(y, 0, 255));
}

[numthreads(64, 1, 1)]
void CSScopeClear(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= SCOPE_LEVELS * SCOPE_ROWS)
        return;
    RWTexture2D<uint> table = ScopeTable();
    table[uint2(id.x % SCOPE_LEVELS, id.x / SCOPE_LEVELS)] = 0;
}

[numthreads(8, 8, 1)]
void CSScopeCount(uint3 id : SV_DispatchThreadID, uint index : SV_GroupIndex)
{
    uint flags = HpDraw.Flags;
    uint width = HpDraw.Width, height = HpDraw.Height;
    bool histogram = (flags & SCOPE_HISTOGRAM) != 0;

    if (histogram)
    {
        for (uint bin = index; bin < 4 * SCOPE_LEVELS; bin += 64)
            ScopeBins[bin] = 0;
        if (index < 4)
            ScopeBands[index] = 0;
    }

    if (index == 0)
        ScopePixels = 0;
    GroupMemoryBarrierWithGroupSync();

    bool inside = id.x < width && id.y < height;
    RWTexture2D<uint> table = ScopeTable();
    uint pixels = WaveActiveSum(inside ? 1u : 0u);
    if (WaveIsFirstLane())
        InterlockedAdd(ScopePixels, pixels);

    if (inside)
    {
        uint3 level;
        if ((flags & SCOPE_PROCEDURAL) != 0)
        {
            // The self-test's picture (Dx12Scopes.SelfTest mirrors it on the CPU): varied levels within and across waves.
            level = uint3((id.x * 7 + id.y * 3) & 255, (id.x ^ id.y) & 255, (id.x * id.y + id.y) & 255);
        }
        else
        {
            Texture2D<float4> frame = HpTexture(HpDraw.Input);
            float3 colour = frame.Load(int3(id.xy, 0)).rgb;
            colour = (flags & SCOPE_LINEAR_INPUT) != 0 ? ScopeEncodeSrgb(colour) : saturate(colour);
            level = min((uint3)(colour * 255.0 + 0.5), 255u);
        }
        uint luma = (13933 * level.r + 46871 * level.g + 4732 * level.b + 32768) >> 16;

        if (histogram)
        {
            uint4 levels = uint4(level, luma);
            [unroll]
            for (uint channel = 0; channel < 4; channel++)
            {
                WaveAddBin(channel * SCOPE_LEVELS + levels[channel]);
                uint bands = WaveActiveBitOr(1u << (levels[channel] >> 3));
                if (WaveIsFirstLane())
                    InterlockedOr(ScopeBands[channel], bands);
            }
        }

        // The column spread of VideoScopes.ColumnsOf: one column when the frame is wider than the scope, the spanned run when narrower.
        if ((flags & SCOPE_WAVEFORM) != 0)
        {
            uint first = id.x * SCOPE_WAVE_COLUMNS / width;
            uint end = max((id.x + 1) * SCOPE_WAVE_COLUMNS / width, first + 1);
            for (uint column = first; column < end; column++)
                WaveAddTable(table, luma, SCOPE_WAVEFORM_ROW + column);
        }

        if ((flags & SCOPE_PARADE) != 0)
        {
            uint first = id.x * SCOPE_PARADE_COLUMNS / width;
            uint end = max((id.x + 1) * SCOPE_PARADE_COLUMNS / width, first + 1);
            for (uint column = first; column < end; column++)
            {
                WaveAddTable(table, level.r, SCOPE_PARADE_ROW + column);
                WaveAddTable(table, level.g, SCOPE_PARADE_ROW + SCOPE_PARADE_COLUMNS + column);
                WaveAddTable(table, level.b, SCOPE_PARADE_ROW + 2 * SCOPE_PARADE_COLUMNS + column);
            }
        }

        if ((flags & SCOPE_VECTORSCOPE) != 0)
        {
            uint2 cell = ScopeVectorCell((int)level.r, (int)level.g, (int)level.b);
            WaveAddTable(table, cell.y, SCOPE_VECTOR_ROW + cell.x);
        }
    }

    GroupMemoryBarrierWithGroupSync();

    // Flush the group's histogram: only bands some wave touched, only bins with counts.
    if (histogram)
    {
        for (uint bin = index; bin < 4 * SCOPE_LEVELS; bin += 64)
        {
            uint channel = bin / SCOPE_LEVELS, level = bin % SCOPE_LEVELS;
            if ((ScopeBands[channel] & (1u << (level >> 3))) != 0 && ScopeBins[bin] != 0)
                InterlockedAdd(table[uint2(level, SCOPE_HISTOGRAM_ROW + channel)], ScopeBins[bin]);
        }
    }

    if (index == 0 && ScopePixels != 0)
        InterlockedAdd(table[uint2(0, SCOPE_STATS_ROW)], ScopePixels);
}
