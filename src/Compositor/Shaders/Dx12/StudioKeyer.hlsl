// ----- Pass 6.0C Studio Green-Screen Keyer & 4-Up Keyer View (D3D12 compute, Shader Model 6.6) -----
//
// Two bindless compute entry points share the exact StudioKeyerConstants (b0) and HpDrawIndices (b1) contract:
//   CSStudioKeyer     Full-frame single-view keyer (Composite, AlphaMatte, DespillOnly, or EdgeSpillHeatmap).
//   CSStudioKeyer4Up  2x2 Quad Keyer View:
//                       Top-Left     (Q0): Final Composite
//                       Top-Right    (Q1): High-Contrast B&W Alpha Matte
//                       Bottom-Left  (Q2): Foreground Despill Only
//                       Bottom-Right (Q3): Edge / Spill Heatmap
//
// Pipeline per pixel:
//   1. Clean-plate difference keying (screen excess normalized by per-pixel clean-plate excess + chromaticity shadow recovery)
//      with optional AI neural alpha matte blend (ViTMatte / MODNet).
//   2. Dual-stage despill: Stage 1 screen-channel clamp against balanced non-screen reference; Stage 2 edge-weighted residual
//      suppression, luma-neutral tint bias, and exact Rec.709 luminance restoration (uniform neutral lift preserves screen excess).
//   3. Background edge light-wrap: 8-tap ring + center background gather blended through edge exposure mask.
//
// Bindings:
//   b0 StudioKeyerConstants (root CBV, 128 bytes)
//   b1 HpDraw (Bindless.hlsli):
//      Input   = foreground SRV
//      Output  = destination RGBA16F UAV
//      Aux     = clean-plate SRV (when KEYER_CLEAN_PLATE is set)
//      More.x  = background plate SRV (when KEYER_HAS_BG is set)
//      More.y  = AI neural matte SRV (when KEYER_AI_MATTE is set)
//      More.z  = view mode (0 Composite, 1 AlphaMatte, 2 DespillOnly, 3 EdgeSpillHeatmap)
//      More.w  = 4-Up divider thickness in pixels (0..16)

#include "Bindless.hlsli"

#define KEYER_CLEAN_PLATE    0x0001u
#define KEYER_BLUE_SCREEN    0x0002u
#define KEYER_HAS_BG         0x0004u
#define KEYER_AI_MATTE       0x0008u
#define KEYER_LIGHT_WRAP     0x0010u
#define KEYER_PREMULTIPLIED  0x0020u

#define KEYER_VIEW_COMPOSITE 0u
#define KEYER_VIEW_MATTE     1u
#define KEYER_VIEW_DESPILL   2u
#define KEYER_VIEW_HEATMAP   3u

static const float3 KeyerLuma709 = float3(0.2126, 0.7152, 0.0722);

cbuffer StudioKeyerConstants : register(b0)
{
    float4 KeyColor;       // rgb uniform key fallback, w screen balance (0..1)
    float4 MatteClip;      // x clipBlack, y clipWhite, z shadowSimilarity, w shadowTolerance
    float4 MatteShape;     // x matteGamma, y aiMatteBlend, z matteSoftness, w edgeHeatmapGain
    float4 Despill;        // x strength, y balance, z lumaRestore, w tint (-1..1, luma-neutral)
    float4 DespillStage2;  // x edgeDespillBoost, y spillHeatmapGain, z residualThreshold, w unused
    float4 LightWrap;      // x intensity, y radiusPx, z lumaBias, w softness
    float4 DividerColor;   // rgba 4-Up crosshair divider color
    float4 SourceSize;     // x 1/srcW, y 1/srcH, z srcW, w srcH
};

// Extracts screen channel and the two non-screen channels for green-screen or blue-screen keying.
void ScreenChannels(float3 rgb, bool blueScreen, out float screen, out float c1, out float c2)
{
    if (blueScreen)
    {
        screen = rgb.b;
        c1 = rgb.r;
        c2 = rgb.g;
    }
    else
    {
        screen = rgb.g;
        c1 = rgb.r;
        c2 = rgb.b;
    }
}

float3 SetScreenChannel(float3 rgb, bool blueScreen, float screen, float c1, float c2)
{
    return blueScreen ? float3(c1, c2, screen) : float3(c1, screen, c2);
}

// Balanced non-screen reference: 0 = max(c1, c2) (strict, preserves saturated tints), 1 = average (aggressive).
float NonScreenRef(float c1, float c2, float balance)
{
    return lerp(max(c1, c2), 0.5 * (c1 + c2), saturate(balance));
}

// Clean-plate difference alpha: exact Vlahos/IBK linear excess ratio + chromaticity-invariant shadow recovery.
float ComputeOpticalAlpha(float3 fg, float3 plate, bool blueScreen, bool useCleanPlate, out float plateExcessOut)
{
    float fgS, fg1, fg2;
    float plS, pl1, pl2;
    ScreenChannels(fg, blueScreen, fgS, fg1, fg2);
    ScreenChannels(plate, blueScreen, plS, pl1, pl2);

    float balance = saturate(KeyColor.w);
    float fgRef = NonScreenRef(fg1, fg2, balance);
    float plRef = NonScreenRef(pl1, pl2, balance);

    float plateExcess = max(plS - plRef, 0.05);
    plateExcessOut = plateExcess;

    float fgExcess = fgS - fgRef;
    if (fgExcess <= 0.0)
        return 1.0;

    float screenRatio = saturate(fgExcess / plateExcess);

    // Shadow recovery on uneven clean plates: darkened screen keeps the clean plate's chromaticity.
    float shadowBoost = 0.0;
    if (useCleanPlate && MatteClip.w > 1e-4)
    {
        float fgLuma = max(dot(fg, KeyerLuma709), 0.01);
        float plLuma = max(dot(plate, KeyerLuma709), 0.01);
        float chromaDist = length((fg / fgLuma) - (plate / plLuma));
        float similarity = max(MatteClip.z, 1e-3);
        float chromaMatch = 1.0 - smoothstep(0.0, similarity, chromaDist);
        float shadowFactor = fgLuma <= plLuma * 1.05 ? 1.0 : saturate(1.0 - (fgLuma - plLuma * 1.05) / max(plLuma, 0.1));
        float excessFloor = saturate(fgExcess / max(plateExcess * 0.25, 0.02));
        shadowBoost = chromaMatch * shadowFactor * excessFloor * saturate(MatteClip.w);
    }

    float screenness = max(screenRatio, shadowBoost);
    return saturate(1.0 - screenness);
}

// Matte clip black/white + gamma shaping.
float ShapeMatte(float rawAlpha)
{
    float clipBlack = saturate(MatteClip.x);
    float clipWhite = max(saturate(MatteClip.y), clipBlack + 1e-4);
    float clipped = saturate((rawAlpha - clipBlack) / (clipWhite - clipBlack));
    float gamma = clamp(MatteShape.x, 0.2, 5.0);
    return pow(clipped, gamma);
}

// Dual-stage despill with exact Rec.709 luminance restoration.
float3 DualStageDespill(float3 fg, float alpha, bool blueScreen, out float spillOut)
{
    float fgS, fg1, fg2;
    ScreenChannels(fg, blueScreen, fgS, fg1, fg2);

    // Stage 1: core screen-channel clamp against balanced non-screen limit.
    float limit = NonScreenRef(fg1, fg2, Despill.y);
    float spill = max(fgS - limit, 0.0);
    spillOut = spill;

    float strength = saturate(Despill.x);
    if (strength <= 1e-5 || spill <= 1e-6)
        return fg;

    float lumaBefore = dot(fg, KeyerLuma709);
    float stage1S = fgS - strength * spill;

    // Stage 2: edge-zone residual spill suppression + luma-neutral tint compensation.
    float edgeFactor = 4.0 * alpha * (1.0 - alpha);
    float residual = max(spill - DespillStage2.z, 0.0);
    float edgeExtra = saturate(DespillStage2.x) * edgeFactor * residual * strength * 0.5;
    float stage2S = max(stage1S - edgeExtra, 0.0);

    // Luma-neutral warm/cool tint shift across the two non-screen channels (preserves dot(rgb, Luma709)).
    float tint = clamp(Despill.w, -1.0, 1.0) * spill * strength * 0.25;
    float w1 = blueScreen ? KeyerLuma709.r : KeyerLuma709.r;
    float w2 = blueScreen ? KeyerLuma709.g : KeyerLuma709.b;
    float adj1 = fg1 + tint * w2;
    float adj2 = fg2 - tint * w1;

    float3 despilled = SetScreenChannel(fg, blueScreen, stage2S, adj1, adj2);

    // Exact Rec.709 luminance restoration: adding a uniform neutral offset keeps screen excess invariant
    // because NonScreenRef(c + d) = NonScreenRef(c) + d and dot(float3(1,1,1), KeyerLuma709) == 1.0.
    float lumaAfter = dot(despilled, KeyerLuma709);
    float lumaDelta = (lumaBefore - lumaAfter) * saturate(Despill.z);
    return saturate(despilled + lumaDelta);
}

// 8-tap ring + center background gather for soft edge light-wrap.
float3 SampleLightWrapBg(Texture2D<float4> bgTex, float2 uv, float radiusPx)
{
    float2 stepUv = SourceSize.xy * max(radiusPx, 1.0);
    float3 sum = bgTex.SampleLevel(HpLinearClamp, uv, 0).rgb * 2.0;
    static const float2 Offsets[8] =
    {
        float2( 1.0,  0.0), float2(-1.0,  0.0),
        float2( 0.0,  1.0), float2( 0.0, -1.0),
        float2( 0.70710678,  0.70710678), float2(-0.70710678,  0.70710678),
        float2( 0.70710678, -0.70710678), float2(-0.70710678, -0.70710678),
    };
    [unroll]
    for (int i = 0; i < 8; i++)
        sum += bgTex.SampleLevel(HpLinearClamp, saturate(uv + Offsets[i] * stepUv), 0).rgb;
    return sum * 0.1;
}

float3 Checkerboard(int2 pixel)
{
    uint cell = (((uint)pixel.x >> 4) ^ ((uint)pixel.y >> 4)) & 1u;
    float v = cell != 0u ? 0.15 : 0.11;
    return float3(v, v, v);
}

// Diagnostic Edge / Spill Heatmap: dimmed luma context + cyan/yellow edge band + magenta/red spill intensity.
float3 RenderHeatmap(float3 fg, float alpha, float spill, float plateExcess)
{
    float luma = dot(fg, KeyerLuma709);
    float3 base = float3(luma, luma, luma) * 0.22;

    float edge = saturate(4.0 * alpha * (1.0 - alpha) * max(MatteShape.w, 0.0));
    float spillNorm = saturate((spill / max(plateExcess, 0.1)) * max(DespillStage2.y, 0.0));

    float3 edgeColor = lerp(float3(0.0, 0.85, 0.95), float3(1.0, 0.92, 0.15), edge);
    float3 spillColor = lerp(float3(0.95, 0.15, 0.65), float3(1.0, 0.18, 0.08), spillNorm);

    return saturate(base + edgeColor * edge * 0.85 + spillColor * spillNorm * 0.95);
}

float4 EvaluateKeyerPixel(float2 uv, int2 pixel, uint viewMode)
{
    uint flags = HpDraw.Flags;
    bool useCleanPlate = (flags & KEYER_CLEAN_PLATE) != 0u;
    bool blueScreen = (flags & KEYER_BLUE_SCREEN) != 0u;
    bool hasBg = (flags & KEYER_HAS_BG) != 0u;
    bool hasAiMatte = (flags & KEYER_AI_MATTE) != 0u;
    bool useLightWrap = (flags & KEYER_LIGHT_WRAP) != 0u;
    bool premultiplied = (flags & KEYER_PREMULTIPLIED) != 0u;

    Texture2D<float4> fgTex = HpTexture(HpDraw.Input);
    float3 fg = fgTex.SampleLevel(HpLinearClamp, uv, 0).rgb;
    float3 plate = useCleanPlate ? HpTexture(HpDraw.Aux).SampleLevel(HpLinearClamp, uv, 0).rgb : KeyColor.rgb;

    float plateExcess;
    float opticalAlpha = ComputeOpticalAlpha(fg, plate, blueScreen, useCleanPlate, plateExcess);
    float alpha = ShapeMatte(opticalAlpha);

    if (hasAiMatte)
    {
        float aiAlpha = saturate(HpTexture(HpDraw.More.y).SampleLevel(HpLinearClamp, uv, 0).r);
        alpha = saturate(lerp(alpha, aiAlpha, saturate(MatteShape.y)));
    }

    float spill;
    float3 fgDespilled = DualStageDespill(fg, alpha, blueScreen, spill);

    if (viewMode == KEYER_VIEW_MATTE)
        return float4(alpha, alpha, alpha, 1.0);

    if (viewMode == KEYER_VIEW_DESPILL)
        return float4(fgDespilled, 1.0);

    if (viewMode == KEYER_VIEW_HEATMAP)
        return float4(RenderHeatmap(fg, alpha, spill, plateExcess), 1.0);

    // Final Composite view: optional edge light-wrap over background plate (or checkerboard when no BG bound).
    float3 fgFinal = fgDespilled;
    float3 bg = hasBg ? HpTexture(HpDraw.More.x).SampleLevel(HpLinearClamp, uv, 0).rgb : Checkerboard(pixel);

    if (useLightWrap && hasBg && LightWrap.x > 1e-4)
    {
        Texture2D<float4> bgTex = HpTexture(HpDraw.More.x);
        float3 bgBlur = SampleLightWrapBg(bgTex, uv, LightWrap.y);

        // Estimate local edge exposure from 4 cardinal matte neighbors + pixel transition factor.
        float2 stepUv = SourceSize.xy * max(LightWrap.y * 0.5, 1.0);
        float dummy;
        float aR = ShapeMatte(ComputeOpticalAlpha(fgTex.SampleLevel(HpLinearClamp, saturate(uv + float2(stepUv.x, 0)), 0).rgb, plate, blueScreen, useCleanPlate, dummy));
        float aL = ShapeMatte(ComputeOpticalAlpha(fgTex.SampleLevel(HpLinearClamp, saturate(uv - float2(stepUv.x, 0)), 0).rgb, plate, blueScreen, useCleanPlate, dummy));
        float aD = ShapeMatte(ComputeOpticalAlpha(fgTex.SampleLevel(HpLinearClamp, saturate(uv + float2(0, stepUv.y)), 0).rgb, plate, blueScreen, useCleanPlate, dummy));
        float aU = ShapeMatte(ComputeOpticalAlpha(fgTex.SampleLevel(HpLinearClamp, saturate(uv - float2(0, stepUv.y)), 0).rgb, plate, blueScreen, useCleanPlate, dummy));
        float neighborAlpha = 0.25 * (aR + aL + aD + aU);

        float edgeMask = saturate(max(alpha * (1.0 - neighborAlpha), alpha * (1.0 - alpha) * 2.0));
        float bgLuma = dot(bgBlur, KeyerLuma709);
        float lumaWeight = lerp(1.0, saturate(bgLuma * 1.5), saturate(LightWrap.z));
        float wrapAmount = saturate(edgeMask * saturate(LightWrap.x) * lumaWeight);
        fgFinal = saturate(fgDespilled + bgBlur * (1.0 - fgDespilled) * wrapAmount);
    }

    if (hasBg)
        return float4(lerp(bg, fgFinal, alpha), 1.0);

    if (premultiplied)
        return float4(fgFinal * alpha, alpha);

    return float4(lerp(bg, fgFinal, alpha), 1.0);
}

[numthreads(8, 8, 1)]
void CSStudioKeyer(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= HpDraw.Width || tid.y >= HpDraw.Height)
        return;

    float2 uv = (float2(tid.xy) + 0.5) / float2(max(HpDraw.Width, 1u), max(HpDraw.Height, 1u));
    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);
    output[int2(tid.xy)] = EvaluateKeyerPixel(uv, int2(tid.xy), HpDraw.More.z);
}

[numthreads(8, 8, 1)]
void CSStudioKeyer4Up(uint3 tid : SV_DispatchThreadID)
{
    uint w = HpDraw.Width;
    uint h = HpDraw.Height;
    if (tid.x >= w || tid.y >= h)
        return;

    uint maxDiv = min(w, h) / 4u;
    uint div = min(HpDraw.More.w, maxDiv);
    uint leftW = (w - div) / 2u;
    uint rightX = leftW + div;
    uint rightW = w - rightX;
    uint topH = (h - div) / 2u;
    uint bottomY = topH + div;
    uint bottomH = h - bottomY;

    RWTexture2D<float4> output = HpRwTexture(HpDraw.Output);

    // 1px..Npx crosshair divider between the four quadrants.
    if ((tid.x >= leftW && tid.x < rightX) || (tid.y >= topH && tid.y < bottomY))
    {
        output[int2(tid.xy)] = DividerColor;
        return;
    }

    bool isRight = tid.x >= rightX;
    bool isBottom = tid.y >= bottomY;
    uint qx = isRight ? rightX : 0u;
    uint qy = isBottom ? bottomY : 0u;
    uint qw = max(isRight ? rightW : leftW, 1u);
    uint qh = max(isBottom ? bottomH : topH, 1u);

    // Quadrant mapping:
    //   Top-Left     (0): Final Composite
    //   Top-Right    (1): High-Contrast B&W Alpha Matte
    //   Bottom-Left  (2): Foreground Despill Only
    //   Bottom-Right (3): Edge / Spill Heatmap
    uint viewMode = (isBottom ? 2u : 0u) | (isRight ? 1u : 0u);
    float2 uv = (float2(tid.x - qx, tid.y - qy) + 0.5) / float2(qw, qh);
    output[int2(tid.xy)] = EvaluateKeyerPixel(uv, int2(tid.xy), viewMode);
}
