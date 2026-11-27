namespace HandPegApp.Models.Effects;

// ----- Raytraced 2.5D effects (Pass 6.0A, lane L4) -----
// DXR 1.2 (OMM + SER), DXR 1.1 RayQuery or the pure compute fallback, whichever the compositor's device runs (Compositor\Dxr\DxrTiers):
// the same picture on every rung. GpuOnly, one card per clip, opt-in per clip. All four share RaytracedSlot; each carries its variant
// (DxrEffectKind) in its first packet's last lane, so the compositor reads a card's kind before its length (Volumetric Light is two
// packets). Lanes follow the parameters (DxrEffectParams reads them back); percentages reach the shader as 0-1 (GpuScale).
public static partial class EffectRegistry
{
    public const string RaytracedShadows = "builtin.dxr.shadows", RaytracedReflections = "builtin.dxr.reflections",
        RefractiveGlass = "builtin.dxr.glass", VolumetricLight = "builtin.dxr.volumetric";

    /// <summary>The compositor slot of the raytraced cards: the first free one after the Color Studio's (31; transitions start at 64).</summary>
    public const GpuShaderSlot RaytracedSlot = (GpuShaderSlot)31;

    /// <summary>The lane of a raytraced card's variant: its first packet's last.</summary>
    public const int RaytracedVariantLane = GpuEffectPacket.Lanes - 1;

    /// <summary>The raytraced cards, in menu order (their GpuVariant is their index).</summary>
    public static IReadOnlyList<string> RaytracedEffects { get; } = [RaytracedShadows, RaytracedReflections, RefractiveGlass, VolumetricLight];

    private static EffectParam Percent(string key, string label, double value, string tip, double min = 0, double max = 100) =>
        new(key, label, Min: min, Max: max, Default: value, Step: 1, Unit: "%", Animation: ParamAnimation.Expression) { GpuScale = 0.01, Tip = tip };

    private static EffectParam Lift(double value) =>
        new("lift", "Lift", Min: 0, Max: 400, Default: value, Step: 1, Unit: "px", Animation: ParamAnimation.Expression)
            { Tip = "How far the clip floats in front of the picture." };

    private static EffectParam LightAt(string key, string label, double value, bool across) =>
        new(key, label, Min: -50, Max: 150, Default: value, Step: 0.5, Unit: "%", Animation: ParamAnimation.Expression)
            { Tip = across ? "Where the light is across the picture." : "Where the light is down the picture." };

    private static EffectParam RaySamples(double value, double least, double most) =>
        new("samples", "Rays", Min: least, Max: most, Default: value, Step: 1) { IsAdvanced = true, Tip = "Rays per pixel: more is smoother, and costs more." };

    private static void RegisterDxr()
    {
        Register(new(RaytracedShadows, "Raytraced Shadows", "3D VFX", EffectZone.Composite,
            [
                Percent("strength", "Strength", 60, "How dark the shadow falls on the picture."),
                Lift(60),
                LightAt("lightX", "Light X", 30, across: true),
                LightAt("lightY", "Light Y", 15, across: false),
                new("height", "Light Height", Min: 10, Max: 400, Default: 120, Step: 1, Unit: "%", Animation: ParamAnimation.Expression)
                    { Tip = "How far in front of the picture the light hangs." },
                new("size", "Light Size", Min: 0, Max: 100, Default: 10, Step: 0.5, Unit: "%", Animation: ParamAnimation.Expression)
                    { Tip = "A bigger light casts a softer edge." },
                RaySamples(16, 4, 64),
            ], EffectCost.Red)
        {
            GpuSlot = RaytracedSlot, GpuVariant = 0, GpuVariantLane = RaytracedVariantLane, GpuOnly = true, Once = true,
            Description = "A soft raytraced shadow the clip casts on the picture.",
        });

        Register(new(RaytracedReflections, "Raytraced Reflections", "3D VFX", EffectZone.Composite,
            [
                Percent("strength", "Strength", 60, "How much of the scene the clip reflects."),
                Percent("roughness", "Roughness", 15, "0 % a mirror; higher blurs the reflection."),
                Percent("fresnel", "Base Reflectance", 4, "Reflection seen head-on; edges always reflect more."),
                Lift(0),
                RaySamples(6, 1, 32),
            ], EffectCost.Red)
        {
            GpuSlot = RaytracedSlot, GpuVariant = 1, GpuVariantLane = RaytracedVariantLane, GpuOnly = true, Once = true,
            Description = "Glossy or mirror raytraced reflections of the scene on the clip.",
        });

        Register(new(RefractiveGlass, "Refractive Glass", "3D VFX", EffectZone.Composite,
            [
                new("ior", "Refraction Index", Min: 1, Max: 2.5, Default: 1.5, Step: 0.01, Animation: ParamAnimation.Expression)
                    { Tip = "How strongly the glass bends light: 1.5 is window glass." },
                new("thickness", "Thickness", Min: 0, Max: 400, Default: 60, Step: 1, Unit: "px", Animation: ParamAnimation.Expression)
                    { Tip = "Thicker glass shifts what lies behind it further." },
                Percent("frost", "Frost", 25, "How frosted the glass is: 0 % clear."),
                Percent("picture", "Clip Showing", 15, "How much of the clip's own picture tints the glass."),
                Lift(0),
                RaySamples(8, 1, 32),
            ], EffectCost.Red)
        {
            GpuSlot = RaytracedSlot, GpuVariant = 2, GpuVariantLane = RaytracedVariantLane, GpuOnly = true, Once = true,
            Description = "The clip as physically refracting frosted glass.",
        });

        Register(new(VolumetricLight, "Volumetric Light", "3D VFX", EffectZone.Composite,
            [
                Percent("strength", "Intensity", 100, "How bright the light shafts are.", max: 400),
                LightAt("lightX", "Light X", 50, across: true),
                LightAt("lightY", "Light Y", 40, across: false),
                Percent("depth", "Light Depth", 20, "Where the light sits between the picture and the clip."),
                Lift(120),
                Percent("density", "Density", 50, "How thick the haze the light shines through is."),
                Percent("scatter", "Forward Scatter", 60, "Higher keeps the shafts bright towards the light.", min: -90, max: 90),
                new("color", "Light Color", ParamKind.Color) { TextDefault = "#FFE6B8", Tip = "The colour of the light." },
                RaySamples(32, 8, 96),
            ], EffectCost.Red)
        {
            GpuSlot = RaytracedSlot, GpuVariant = 3, GpuVariantLane = RaytracedVariantLane, GpuOnly = true, Once = true,
            Description = "Raytraced light shafts through the clip's holes.",
        });
    }
}
