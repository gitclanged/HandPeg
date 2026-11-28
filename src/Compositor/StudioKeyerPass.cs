using System.Runtime.InteropServices;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Compositor.Dx12;
using Float3 = System.Numerics.Vector3;
using Float4 = System.Numerics.Vector4;

namespace HandPegApp.Compositor;

// ----- Pass 6.0C Studio Green-Screen Keyer & 4-Up Keyer View -----
//
// Host pass for Shaders\Dx12\StudioKeyer.hlsl (CSStudioKeyer + CSStudioKeyer4Up) and exact CPU reference math:
//   - Clean-plate difference keying (per-pixel normalized screen excess + chromaticity-invariant shadow recovery)
//   - Dual-stage despill with exact Rec.709 luminance restoration
//   - Background edge light-wrap
//   - 4-Up Keyer View quad composite (Final Composite | High-Contrast B&W Alpha Matte | Foreground Despill Only | Edge/Spill Heatmap)
//   - AiWorker MatteRefineJobKind seam for trimap-free neural alpha refinement (tools\AiWorker\MatteHandler.cs)

/// <summary>Bit flags mirroring StudioKeyer.hlsl KEYER_* constants.</summary>
[Flags]
internal enum StudioKeyerFlags : uint
{
    None = 0,
    CleanPlate = 0x0001,
    BlueScreen = 0x0002,
    HasBackground = 0x0004,
    AiMatte = 0x0008,
    LightWrap = 0x0010,
    Premultiplied = 0x0020,
}

/// <summary>Output view mode for the Studio Keyer pass.</summary>
internal enum StudioKeyerViewMode : uint
{
    /// <summary>Final despilled and light-wrapped composite over background.</summary>
    Composite = 0,

    /// <summary>High-contrast black-and-white alpha matte.</summary>
    AlphaMatte = 1,

    /// <summary>Despilled foreground RGB only (for skin tone and hair inspection).</summary>
    DespillOnly = 2,

    /// <summary>Diagnostic Edge / Spill Heatmap (cyan-yellow transition edge + magenta-red spill).</summary>
    EdgeSpillHeatmap = 3,

    /// <summary>2x2 4-Up Keyer View quad composite showing all four views simultaneously.</summary>
    Quad4Up = 4,
}

/// <summary>User-facing parameters for the Studio Green-Screen Keyer.</summary>
internal sealed record StudioKeyerSettings
{
    public Float3 KeyColor { get; init; } = new(0.05f, 0.72f, 0.12f);
    public bool BlueScreen { get; init; }
    public float ScreenBalance { get; init; } = 0.5f;
    public float ClipBlack { get; init; } = 0.05f;
    public float ClipWhite { get; init; } = 0.95f;
    public float ShadowSimilarity { get; init; } = 0.22f;
    public float ShadowTolerance { get; init; } = 0.85f;
    public float MatteGamma { get; init; } = 1.0f;
    public float AiMatteBlend { get; init; } = 0.5f;
    public float MatteSoftness { get; init; }
    public float EdgeHeatmapGain { get; init; } = 1.0f;

    public float DespillStrength { get; init; } = 1.0f;
    public float DespillBalance { get; init; } = 0.5f;
    public float LumaRestore { get; init; } = 1.0f;
    public float DespillTint { get; init; }
    public float EdgeDespillBoost { get; init; } = 0.35f;
    public float SpillHeatmapGain { get; init; } = 1.5f;
    public float ResidualThreshold { get; init; } = 0.02f;

    public float LightWrapIntensity { get; init; } = 0.25f;
    public float LightWrapRadiusPx { get; init; } = 6.0f;
    public float LightWrapLumaBias { get; init; } = 0.5f;
    public float LightWrapSoftness { get; init; } = 0.5f;

    /// <summary>4-Up crosshair divider color (default #2A2A30 matching HandPeg inspector borders).</summary>
    public Float4 DividerColor { get; init; } = new(0x2A / 255f, 0x2A / 255f, 0x30 / 255f, 1.0f);

    public int DividerPx { get; init; } = 1;
    public StudioKeyerViewMode ViewMode { get; init; } = StudioKeyerViewMode.Composite;

    public static StudioKeyerSettings Default { get; } = new();
}

/// <summary>StudioKeyerConstants (StudioKeyer.hlsl, b0): eight float4 registers, 128 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct StudioKeyerConstants
{
    public Float4 KeyColor;
    public Float4 MatteClip;
    public Float4 MatteShape;
    public Float4 Despill;
    public Float4 DespillStage2;
    public Float4 LightWrap;
    public Float4 DividerColor;
    public Float4 SourceSize;

    public static StudioKeyerConstants From(StudioKeyerSettings s, int width, int height)
    {
        var w = Math.Max(width, 1);
        var h = Math.Max(height, 1);
        var clipBlack = Math.Clamp(s.ClipBlack, 0f, 0.99f);
        var clipWhite = Math.Clamp(s.ClipWhite, clipBlack + 1e-4f, 1f);
        return new StudioKeyerConstants
        {
            KeyColor = new Float4(s.KeyColor.X, s.KeyColor.Y, s.KeyColor.Z, Math.Clamp(s.ScreenBalance, 0f, 1f)),
            MatteClip = new Float4(clipBlack, clipWhite, Math.Max(s.ShadowSimilarity, 1e-3f), Math.Clamp(s.ShadowTolerance, 0f, 1f)),
            MatteShape = new Float4(Math.Clamp(s.MatteGamma, 0.2f, 5f), Math.Clamp(s.AiMatteBlend, 0f, 1f), Math.Clamp(s.MatteSoftness, 0f, 1f), Math.Max(s.EdgeHeatmapGain, 0f)),
            Despill = new Float4(Math.Clamp(s.DespillStrength, 0f, 1f), Math.Clamp(s.DespillBalance, 0f, 1f), Math.Clamp(s.LumaRestore, 0f, 1f), Math.Clamp(s.DespillTint, -1f, 1f)),
            DespillStage2 = new Float4(Math.Clamp(s.EdgeDespillBoost, 0f, 1f), Math.Max(s.SpillHeatmapGain, 0f), Math.Clamp(s.ResidualThreshold, 0f, 0.5f), 0f),
            LightWrap = new Float4(Math.Clamp(s.LightWrapIntensity, 0f, 1f), Math.Clamp(s.LightWrapRadiusPx, 0f, 32f), Math.Clamp(s.LightWrapLumaBias, 0f, 1f), Math.Clamp(s.LightWrapSoftness, 0f, 1f)),
            DividerColor = s.DividerColor,
            SourceSize = new Float4(1f / w, 1f / h, w, h),
        };
    }
}

/// <summary>Pixel bounds of one quadrant inside the 4-Up Keyer View.</summary>
internal readonly record struct StudioKeyerQuadRect(StudioKeyerViewMode View, int X, int Y, int Width, int Height)
{
    public bool Contains(int px, int py) => px >= X && px < X + Width && py >= Y && py < Y + Height;
}

/// <summary>Exact integer 2x2 quad partition math for CSStudioKeyer4Up and UI hit-testing.</summary>
internal readonly record struct StudioKeyerQuadLayout(
    int Width,
    int Height,
    int DividerPx,
    StudioKeyerQuadRect Composite,
    StudioKeyerQuadRect AlphaMatte,
    StudioKeyerQuadRect DespillOnly,
    StudioKeyerQuadRect EdgeSpillHeatmap)
{
    public static StudioKeyerQuadLayout Compute(int width, int height, int dividerPx = 1)
    {
        var w = Math.Max(width, 2);
        var h = Math.Max(height, 2);
        var maxDiv = Math.Min(w, h) / 4;
        var div = Math.Clamp(dividerPx, 0, maxDiv);

        var leftW = (w - div) / 2;
        var rightX = leftW + div;
        var rightW = w - rightX;

        var topH = (h - div) / 2;
        var bottomY = topH + div;
        var bottomH = h - bottomY;

        return new StudioKeyerQuadLayout(
            w, h, div,
            Composite: new StudioKeyerQuadRect(StudioKeyerViewMode.Composite, 0, 0, leftW, topH),
            AlphaMatte: new StudioKeyerQuadRect(StudioKeyerViewMode.AlphaMatte, rightX, 0, rightW, topH),
            DespillOnly: new StudioKeyerQuadRect(StudioKeyerViewMode.DespillOnly, 0, bottomY, leftW, bottomH),
            EdgeSpillHeatmap: new StudioKeyerQuadRect(StudioKeyerViewMode.EdgeSpillHeatmap, rightX, bottomY, rightW, bottomH));
    }

    public bool IsDivider(int px, int py)
    {
        if (px < 0 || py < 0 || px >= Width || py >= Height)
            return false;
        return (px >= Composite.Width && px < AlphaMatte.X) || (py >= Composite.Height && py < DespillOnly.Y);
    }

    /// <summary>Maps an output pixel to its quadrant view and normalized source UV; returns false on divider or out-of-bounds.</summary>
    public bool TryMapPixel(int px, int py, out StudioKeyerViewMode view, out float u, out float v)
    {
        if (px < 0 || py < 0 || px >= Width || py >= Height || IsDivider(px, py))
        {
            view = StudioKeyerViewMode.Composite;
            u = v = 0f;
            return false;
        }

        var rect = px >= AlphaMatte.X
            ? (py >= EdgeSpillHeatmap.Y ? EdgeSpillHeatmap : AlphaMatte)
            : (py >= DespillOnly.Y ? DespillOnly : Composite);

        view = rect.View;
        u = (px - rect.X + 0.5f) / Math.Max(rect.Width, 1);
        v = (py - rect.Y + 0.5f) / Math.Max(rect.Height, 1);
        return true;
    }

    public IReadOnlyList<StudioKeyerQuadRect> Quadrants => [Composite, AlphaMatte, DespillOnly, EdgeSpillHeatmap];
}

/// <summary>
/// Studio Green-Screen Keyer compute pass (DX12) and CPU reference evaluator.
/// </summary>
internal static class StudioKeyerPass
{
    /// <summary>Dedicated AiWorker job kind owned by tools\AiWorker\MatteHandler.cs (trimap-free ViTMatte / MODNet refinement).</summary>
    public const AiJobKind MatteRefineJobKind = (AiJobKind)12;

    public static readonly Float3 Luma709 = new(0.2126f, 0.7152f, 0.0722f);

    /// <summary>
    /// Dispatches CSStudioKeyer (single view) or CSStudioKeyer4Up (2x2 quad view) onto <paramref name="list"/>.
    /// Foreground, optional clean plate, optional background, and optional AI matte must be readable; output must be in UnorderedAccess.
    /// </summary>
    public static bool Dispatch(
        Dx12Device gpu,
        Dx12CommandList list,
        StudioKeyerSettings settings,
        uint foregroundSrv,
        uint outputUav,
        int width,
        int height,
        uint cleanPlateSrv = Dx12Bindless.NullTexture2D,
        uint backgroundSrv = Dx12Bindless.NullTexture2D,
        uint aiMatteSrv = Dx12Bindless.NullTexture2D,
        bool premultipliedOutput = true)
    {
        if (!Dx12Passes.Supported(gpu) || width < 1 || height < 1)
            return false;

        var flags = StudioKeyerFlags.None;
        if (cleanPlateSrv != Dx12Bindless.NullTexture2D)
            flags |= StudioKeyerFlags.CleanPlate;
        if (settings.BlueScreen)
            flags |= StudioKeyerFlags.BlueScreen;
        if (backgroundSrv != Dx12Bindless.NullTexture2D)
            flags |= StudioKeyerFlags.HasBackground;
        if (aiMatteSrv != Dx12Bindless.NullTexture2D)
            flags |= StudioKeyerFlags.AiMatte;
        if (settings.LightWrapIntensity > 1e-4f && backgroundSrv != Dx12Bindless.NullTexture2D)
            flags |= StudioKeyerFlags.LightWrap;
        if (premultipliedOutput)
            flags |= StudioKeyerFlags.Premultiplied;

        var draw = Dx12DrawIndices.Of(foregroundSrv, outputUav, width, height);
        draw.Aux = cleanPlateSrv;
        draw.Flags = (uint)flags;
        draw.MoreX = backgroundSrv;
        draw.MoreY = aiMatteSrv;
        draw.MoreZ = (uint)settings.ViewMode;
        draw.MoreW = (uint)Math.Max(settings.DividerPx, 0);

        var constants = gpu.Upload.Constants(StudioKeyerConstants.From(settings, width, height));
        var entry = settings.ViewMode == StudioKeyerViewMode.Quad4Up ? "CSStudioKeyer4Up" : "CSStudioKeyer";
        Dx12Passes.Dispatch(gpu, list, entry, draw, constants.Gpu, Groups(width, 8), Groups(height, 8));
        return true;
    }

    // ----- CPU reference math (formula-for-formula parity with StudioKeyer.hlsl) -----

    public static float Luma(Float3 rgb) => Float3.Dot(rgb, Luma709);

    public static float EvaluateCleanPlateAlpha(Float3 fg, Float3 plate, in StudioKeyerConstants c, bool blueScreen, bool useCleanPlate, out float plateExcess)
    {
        ScreenChannels(fg, blueScreen, out var fgS, out var fg1, out var fg2);
        ScreenChannels(plate, blueScreen, out var plS, out var pl1, out var pl2);

        var balance = Saturate(c.KeyColor.W);
        var fgRef = NonScreenRef(fg1, fg2, balance);
        var plRef = NonScreenRef(pl1, pl2, balance);

        plateExcess = MathF.Max(plS - plRef, 0.05f);
        var fgExcess = fgS - fgRef;
        if (fgExcess <= 0f)
            return 1f;

        var screenRatio = Saturate(fgExcess / plateExcess);
        var shadowBoost = 0f;
        if (useCleanPlate && c.MatteClip.W > 1e-4f)
        {
            var fgLuma = MathF.Max(Luma(fg), 0.01f);
            var plLuma = MathF.Max(Luma(plate), 0.01f);
            var chromaDist = (fg / fgLuma - plate / plLuma).Length();
            var similarity = MathF.Max(c.MatteClip.Z, 1e-3f);
            var chromaMatch = 1f - Smoothstep(0f, similarity, chromaDist);
            var shadowFactor = fgLuma <= plLuma * 1.05f ? 1f : Saturate(1f - (fgLuma - plLuma * 1.05f) / MathF.Max(plLuma, 0.1f));
            var excessFloor = Saturate(fgExcess / MathF.Max(plateExcess * 0.25f, 0.02f));
            shadowBoost = chromaMatch * shadowFactor * excessFloor * Saturate(c.MatteClip.W);
        }

        return Saturate(1f - MathF.Max(screenRatio, shadowBoost));
    }

    public static float ShapeMatte(float rawAlpha, in StudioKeyerConstants c)
    {
        var clipBlack = Saturate(c.MatteClip.X);
        var clipWhite = MathF.Max(Saturate(c.MatteClip.Y), clipBlack + 1e-4f);
        var clipped = Saturate((rawAlpha - clipBlack) / (clipWhite - clipBlack));
        var gamma = Math.Clamp(c.MatteShape.X, 0.2f, 5f);
        return MathF.Pow(clipped, gamma);
    }

    public static Float3 EvaluateDespill(Float3 fg, float alpha, in StudioKeyerConstants c, bool blueScreen, out float spill)
    {
        ScreenChannels(fg, blueScreen, out var fgS, out var fg1, out var fg2);
        var limit = NonScreenRef(fg1, fg2, c.Despill.Y);
        spill = MathF.Max(fgS - limit, 0f);

        var strength = Saturate(c.Despill.X);
        if (strength <= 1e-5f || spill <= 1e-6f)
            return fg;

        var lumaBefore = Luma(fg);
        var stage1S = fgS - strength * spill;

        var edgeFactor = 4f * alpha * (1f - alpha);
        var residual = MathF.Max(spill - c.DespillStage2.Z, 0f);
        var edgeExtra = Saturate(c.DespillStage2.X) * edgeFactor * residual * strength * 0.5f;
        var stage2S = MathF.Max(stage1S - edgeExtra, 0f);

        var tint = Math.Clamp(c.Despill.W, -1f, 1f) * spill * strength * 0.25f;
        var w1 = Luma709.X;
        var w2 = blueScreen ? Luma709.Y : Luma709.Z;
        var adj1 = fg1 + tint * w2;
        var adj2 = fg2 - tint * w1;

        var despilled = SetScreenChannel(blueScreen, stage2S, adj1, adj2);
        var lumaAfter = Luma(despilled);
        var lumaDelta = (lumaBefore - lumaAfter) * Saturate(c.Despill.Z);
        return Saturate(despilled + new Float3(lumaDelta));
    }

    public static Float3 EvaluateHeatmap(Float3 fg, float alpha, float spill, float plateExcess, in StudioKeyerConstants c)
    {
        var luma = Luma(fg);
        var baseColor = new Float3(luma) * 0.22f;
        var edge = Saturate(4f * alpha * (1f - alpha) * MathF.Max(c.MatteShape.W, 0f));
        var spillNorm = Saturate(spill / MathF.Max(plateExcess, 0.1f) * MathF.Max(c.DespillStage2.Y, 0f));

        var edgeColor = Float3.Lerp(new Float3(0f, 0.85f, 0.95f), new Float3(1f, 0.92f, 0.15f), edge);
        var spillColor = Float3.Lerp(new Float3(0.95f, 0.15f, 0.65f), new Float3(1f, 0.18f, 0.08f), spillNorm);
        return Saturate(baseColor + edgeColor * (edge * 0.85f) + spillColor * (spillNorm * 0.95f));
    }

    public static Float4 EvaluatePixel(
        Float3 fg,
        Float3? cleanPlate,
        Float3? background,
        float? aiMatte,
        in StudioKeyerConstants c,
        StudioKeyerFlags flags,
        StudioKeyerViewMode viewMode,
        int px = 0,
        int py = 0,
        Float3? lightWrapBgBlur = null,
        float? neighborAlpha = null)
    {
        var useCleanPlate = (flags & StudioKeyerFlags.CleanPlate) != 0 && cleanPlate.HasValue;
        var blueScreen = (flags & StudioKeyerFlags.BlueScreen) != 0;
        var hasBg = (flags & StudioKeyerFlags.HasBackground) != 0 && background.HasValue;
        var useAiMatte = (flags & StudioKeyerFlags.AiMatte) != 0 && aiMatte.HasValue;
        var useLightWrap = (flags & StudioKeyerFlags.LightWrap) != 0 && hasBg && c.LightWrap.X > 1e-4f;
        var premultiplied = (flags & StudioKeyerFlags.Premultiplied) != 0;

        var plate = useCleanPlate ? cleanPlate!.Value : new Float3(c.KeyColor.X, c.KeyColor.Y, c.KeyColor.Z);
        var optical = EvaluateCleanPlateAlpha(fg, plate, c, blueScreen, useCleanPlate, out var plateExcess);
        var alpha = ShapeMatte(optical, c);

        if (useAiMatte)
            alpha = Saturate(Lerp(alpha, Saturate(aiMatte!.Value), Saturate(c.MatteShape.Y)));

        var fgDespilled = EvaluateDespill(fg, alpha, c, blueScreen, out var spill);

        if (viewMode == StudioKeyerViewMode.AlphaMatte)
            return new Float4(alpha, alpha, alpha, 1f);
        if (viewMode == StudioKeyerViewMode.DespillOnly)
            return new Float4(fgDespilled, 1f);
        if (viewMode == StudioKeyerViewMode.EdgeSpillHeatmap)
            return new Float4(EvaluateHeatmap(fg, alpha, spill, plateExcess, c), 1f);

        var bg = hasBg ? background!.Value : Checkerboard(px, py);
        var fgFinal = fgDespilled;

        if (useLightWrap)
        {
            var bgBlur = lightWrapBgBlur ?? bg;
            var nAlpha = neighborAlpha ?? alpha;
            var edgeMask = Saturate(MathF.Max(alpha * (1f - nAlpha), alpha * (1f - alpha) * 2f));
            var lumaWeight = Lerp(1f, Saturate(Luma(bgBlur) * 1.5f), Saturate(c.LightWrap.Z));
            var wrapAmount = Saturate(edgeMask * Saturate(c.LightWrap.X) * lumaWeight);
            fgFinal = Saturate(fgDespilled + bgBlur * (Float3.One - fgDespilled) * wrapAmount);
        }

        if (hasBg)
            return new Float4(Float3.Lerp(bg, fgFinal, alpha), 1f);
        if (premultiplied)
            return new Float4(fgFinal * alpha, alpha);
        return new Float4(Float3.Lerp(bg, fgFinal, alpha), 1f);
    }

    private static uint Groups(int pixels, int per) => (uint)((Math.Max(pixels, 1) + per - 1) / per);

    private static void ScreenChannels(Float3 rgb, bool blueScreen, out float screen, out float c1, out float c2)
    {
        if (blueScreen)
            (screen, c1, c2) = (rgb.Z, rgb.X, rgb.Y);
        else
            (screen, c1, c2) = (rgb.Y, rgb.X, rgb.Z);
    }

    private static Float3 SetScreenChannel(bool blueScreen, float screen, float c1, float c2) =>
        blueScreen ? new Float3(c1, c2, screen) : new Float3(c1, screen, c2);

    private static float NonScreenRef(float c1, float c2, float balance) =>
        Lerp(MathF.Max(c1, c2), 0.5f * (c1 + c2), Saturate(balance));

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static float Saturate(float x) => Math.Clamp(x, 0f, 1f);

    private static Float3 Saturate(Float3 v) => new(Saturate(v.X), Saturate(v.Y), Saturate(v.Z));

    private static float Smoothstep(float edge0, float edge1, float x)
    {
        var t = Saturate((x - edge0) / MathF.Max(edge1 - edge0, 1e-6f));
        return t * t * (3f - 2f * t);
    }

    private static Float3 Checkerboard(int px, int py)
    {
        var cell = (((uint)px >> 4) ^ ((uint)py >> 4)) & 1u;
        var v = cell != 0u ? 0.15f : 0.11f;
        return new Float3(v);
    }
}
