using System.Globalization;
using System.Numerics;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Compositor.Dxr;
using HandPegApp.Compositor.Native;
using HandPegApp.Models.Effects;
using HandPegApp.Services;
using Float4 = System.Numerics.Vector4;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0A lane L4, the raytraced 2.5D effects on every rung of the ladder: DXR 1.2 (Opacity Micromaps + Shader Execution Reordering),
/// DXR 1.1 inline RayQuery and the pure DX12 compute fallback, with D3D12 WARP and ARM64 Adreno simulated from their capabilities. The
/// policy, the ABI, the micromap curve and bake, the TLAS instances and the cards are checked on the CPU; the pixels on a real D3D12 WARP
/// device (the compute rung against the CPU reference, the GPU bake against the CPU's) and on this PC's own GPU where it runs DXR 1.1 or
/// 1.2 (each against the compute rung). The golden text is the same on every PC; what ran where goes to the console.
/// </summary>
/// <remarks>Join glue: Program.cs registers <c>run.Suite("DxrCapability60ATests", DxrCapability60ATests.All);</c>.</remarks>
public static class DxrCapability60ATests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("dxr-tier-ladder", "# The 3-tier ladder: each GPU class on its rung, the request holding it down, a missing blob stepping down.", Ladder);
        yield return GoldenKit.Case("dxr-native-layout", "# The DXR structures are d3d12.h's size, byte for byte (an ABI slip corrupts the driver's reads).", Layout);
        yield return GoldenKit.Case("dxr-omm-curve", "# Opacity Micromaps: the bird curve maps every micro-triangle to one index and back, tiling the triangle.", Curve);
        yield return GoldenKit.Case("dxr-omm-bake", "# The OMM bake is conservative: OPAQUE and TRANSPARENT never disagree with the alpha test.", Bake);
        yield return GoldenKit.Case("dxr-scene-instances", "# A pass's TLAS: one instance per plane, its id the plane, masked SELF or OTHERS, the canvas opaque.", Instances);
        yield return GoldenKit.Case("dxr-effect-cards", "# The four raytraced cards: concise microcopy, one per clip, their kind first, read back as set.", Cards);
        yield return GoldenKit.Case("dxr-reference-physics", "# The CPU reference behaves physically: soft penumbrae, mirror images, Snell's shift, shafts through holes.", Physics);
        yield return GoldenKit.Case("dxr-gpu-parity", "# Pixels on real devices: compute on WARP against the CPU, DXR 1.1 and 1.2 against compute where present.", GpuParity);
    }

    // ----- Capabilities of the classes of GPU the ladder places -----

    private static Dx12Capabilities Caps(uint shaderModel, uint raytracing, bool warp = false, bool adreno = false, bool uma = false, uint binding = 3, bool reorders = false) => new()
    {
        FeatureLevel = D3D12.FeatureLevel12_1,
        ShaderModel = shaderModel,
        RaytracingTier = raytracing,
        ResourceBindingTier = binding,
        ResourceHeapTier = 2,
        IsWarp = warp,
        IsArm64 = adreno,
        IsArm64Adreno = adreno,
        TileBasedRenderer = adreno,
        UnifiedMemory = uma || adreno || warp,
        SerReorders = reorders,
    };

    private static readonly (string Name, Dx12Capabilities Caps)[] Classes =
    [
        ("DXR 1.2 GPU (SM 6.9, tier 1.2, SER reorders)", Caps(D3D12.ShaderModel6_9, D3D12.RaytracingTier1_2, reorders: true)),
        ("DXR 1.1 GPU (SM 6.8, tier 1.1)", Caps(D3D12.ShaderModel6_8, D3D12.RaytracingTier1_1)),
        ("GTX 1070 class (SM 6.6, DXR 1.0 driver)", Caps(D3D12.ShaderModel6_6, D3D12.RaytracingTier1_0)),
        ("GTX 1070 class (SM 6.6, no DXR)", Caps(D3D12.ShaderModel6_6, D3D12.RaytracingTierNone)),
        ("D3D12 WARP (SM 6.6, reports DXR 1.1)", Caps(D3D12.ShaderModel6_6, D3D12.RaytracingTier1_1, warp: true)),
        ("ARM64 Adreno (SM 6.6, tile-based UMA)", Caps(D3D12.ShaderModel6_6, D3D12.RaytracingTierNone, adreno: true)),
        ("ARM64 Adreno reporting DXR 1.1", Caps(D3D12.ShaderModel6_7, D3D12.RaytracingTier1_1, adreno: true)),
        ("SM 6.5, binding tier 2 (not bindless)", Caps(D3D12.ShaderModel6_5, D3D12.RaytracingTier1_1, binding: 2)),
    ];

    private static void Ladder(Action<bool, string> expect, System.Text.StringBuilder text)
    {
        GpuRenderTier[] want = [GpuRenderTier.Dxr12, GpuRenderTier.RayQuery, GpuRenderTier.Compute, GpuRenderTier.Compute, GpuRenderTier.Compute,
            GpuRenderTier.Compute, GpuRenderTier.Compute, GpuRenderTier.Unknown];
        for (var i = 0; i < Classes.Length; i++)
        {
            var (name, caps) = Classes[i];
            var choice = DxrTiers.Choose(caps);
            text.Append("  ").Append(name).Append(" -> ").Append(choice.Label).Append(choice.Kernel.Length > 0 ? " " + choice.Kernel : "").Append(" (").Append(choice.Why).Append(")\n");
            expect(choice.Tier == want[i], want[i] == GpuRenderTier.Unknown ? $"{name} draws without raytracing" : $"{name} runs on {GpuRenderTiers.Label(want[i])}");
        }

        var dxr12 = DxrTiers.Choose(Classes[0].Caps);
        expect(dxr12.OpacityMicromaps && dxr12.Reorders && dxr12.Kernel == DxrTiers.SerLibrary, "DXR 1.2 traces through the SER library with OMMs, and the device reorders");
        expect(DxrTiers.Choose(Classes[1].Caps) is { OpacityMicromaps: false, Kernel: DxrTiers.RayQueryKernel }, "DXR 1.1 traces inline from compute, no OMMs");
        expect(DxrTiers.Choose(Classes[4].Caps).Kernel == DxrTiers.ComputeKernel, "WARP takes the analytic compute kernel though it reports DXR 1.1");
        expect(DxrTiers.Choose(Classes[6].Caps).Kernel == DxrTiers.ComputeKernel, "Adreno keeps the compute kernel though it reports DXR 1.1");

        // The request (FrameSceneHeader.RaytracingRequest) holds a DXR 1.2 GPU down.
        var top = Classes[0].Caps;
        expect(DxrTiers.Choose(top, GpuRenderTiers.RequestOff).Tier == GpuRenderTier.Unknown, "Off draws the clip without raytracing");
        expect(DxrTiers.Choose(top, GpuRenderTiers.RequestComputeOnly).Tier == GpuRenderTier.Compute, "Compute Only holds it to the fallback");
        expect(DxrTiers.Choose(top, GpuRenderTiers.RequestRayQueryAtMost).Tier == GpuRenderTier.RayQuery, "RayQuery At Most holds it to DXR 1.1");
        expect(DxrTiers.Choose(Classes[2].Caps, GpuRenderTiers.RequestRayQueryAtMost).Tier == GpuRenderTier.Compute, "and never lifts a compute GPU");

        // A build without a rung's DXIL steps down rather than failing.
        expect(DxrTiers.Choose(top, has: name => name != DxrTiers.SerLibrary && DxilLibrary.Has(name)).Tier == GpuRenderTier.RayQuery, "no DXR 1.2 library: DXR 1.1");
        expect(DxrTiers.Choose(top, has: name => name == DxrTiers.ComputeKernel).Tier == GpuRenderTier.Compute, "no RayQuery kernel either: compute");
        expect(DxrTiers.Choose(top, has: _ => false).Tier == GpuRenderTier.Unknown, "no kernel at all: off, never a crash");
        expect(DxrTiers.Choose(Dx12Capabilities.None).Tier == GpuRenderTier.Unknown, "no device: off");

        // This build carries every rung's DXIL.
        foreach (var blob in new[] { DxrTiers.ComputeKernel, DxrTiers.RayQueryKernel, DxrTiers.SerLibrary, DxrTiers.OmmBaker })
            expect(DxilLibrary.Has(blob), $"the build embeds {blob}");

        // Samples: halved on the compute rung of a software or unified-memory device, never below the shadow's 4.
        var adreno = Classes[5].Caps;
        var adrenoChoice = DxrTiers.Choose(adreno);
        expect(DxrTiers.Samples(DxrEffectKind.Shadow, 16, adrenoChoice, adreno) == 8, "Adreno: a 16-ray shadow takes 8");
        expect(DxrTiers.Samples(DxrEffectKind.Shadow, 6, adrenoChoice, adreno) == 4, "but keeps 4 for its penumbra");
        expect(DxrTiers.Samples(DxrEffectKind.Reflect, 1, adrenoChoice, adreno) == 1, "a mirror keeps its one ray");
        expect(DxrTiers.Samples(DxrEffectKind.Volume, 32, dxr12, top) == 32, "DXR 1.2 takes every ray asked");
        expect(DxrTiers.Samples(DxrEffectKind.Reflect, 500, dxr12, top) == 64 && DxrTiers.Samples(DxrEffectKind.Volume, 500, dxr12, top) == 96,
            "and at most 64 (96 for volumetric light, its card's top)");
    }

    private static void Layout(Action<bool, string> expect)
    {
        foreach (var (name, size, expected) in DxrLayout.Sizes())
            expect(size == expected, $"{name}: {expected} bytes");
        var exception = Record(DxrLayout.Verify);
        expect(exception is null, "DxrLayout.Verify passes (the renderer checks it before its first build)");
        expect(OmmDesc.Of(64, 5, DxrApi.OmmFormat4State).LevelAndFormat == (5u | 2u << 16), "an OMM's level is its low 16 bits, its format the high 16");
    }

    private static void Curve(Action<bool, string> expect)
    {
        for (var level = 0; level <= 6; level++)
        {
            var count = DxrOmmBaker.MicroTriangles(level);
            var seen = new HashSet<uint>();
            var roundTrip = true;
            var area = 0.0;
            var lattice = true;
            var inside = true;
            var n = 1 << level;
            for (var i = 0u; i < count; i++)
            {
                var (b0, b1, b2) = DxrOmmBaker.MicroTriangle(i, level);
                var centroid = (b0 + b1 + b2) / 3;
                var back = DxrOmmBaker.IndexOf(centroid.X, centroid.Y, level);
                roundTrip &= back == i;
                seen.Add(back);
                area += Math.Abs((b1.X - b0.X) * (b2.Y - b0.Y) - (b2.X - b0.X) * (b1.Y - b0.Y)) / 2;
                foreach (var b in new[] { b0, b1, b2 })
                {
                    lattice &= Math.Abs(b.X * n - MathF.Round(b.X * n)) < 1e-6 && Math.Abs(b.Y * n - MathF.Round(b.Y * n)) < 1e-6;
                    inside &= b.X >= -1e-6 && b.Y >= -1e-6 && b.X + b.Y <= 1 + 1e-6;
                }
            }

            expect(roundTrip && seen.Count == count, $"level {level}: all {count} micro-triangles map to their own index and back");
            expect(Math.Abs(area - 0.5) < 1e-6 && lattice && inside, $"level {level}: they lie on the 1/{n} lattice inside the triangle and tile it");
        }

        expect(DxrOmmBaker.LevelFor(64, 48) == DxrOmmBaker.MinLevel, "a small matte takes the least subdivision (level 2)");
        expect(DxrOmmBaker.LevelFor(1920, 1080) == 6, "1080p: level 6, a micro-triangle about 30 texels across");
        expect(DxrOmmBaker.LevelFor(16384, 16384) == DxrOmmBaker.MaxLevel, "16K: capped at level 7 (2 KB a plane)");
        expect(DxrOmmBaker.WordsPerTriangle(6) * 4 == 1024, "level 6 is 1 KB a triangle at 2 bits a micro-triangle");
    }

    private static void Bake(Action<bool, string> expect, System.Text.StringBuilder text)
    {
        // A disc with a hole (a HUD ring), 64 x 64 texels.
        const int size = 64;
        var alpha = new float[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var r = MathF.Sqrt(MathF.Pow(x + 0.5f - 32, 2) + MathF.Pow(y + 0.5f - 32, 2));
                alpha[y * size + x] = r is < 28 and > 12 ? 1 : 0;
            }
        }

        foreach (var level in new[] { 3, 5 })
        {
            var data = DxrOmmBaker.BakeCpu(alpha, size, size, level, 1, 0.5f);
            var wrong = 0;
            var random = new Random(60);
            for (var k = 0; k < 40000; k++)
            {
                var (u, v) = ((float)random.NextDouble(), (float)random.NextDouble());
                if (u + v > 1)
                    (u, v) = (1 - u, 1 - v);
                var triangle = k & 1;
                var state = DxrOmmBaker.StateIn(data, level, triangle, DxrOmmBaker.IndexOf(u, v, level));
                var uv = triangle == 0 ? new Vector2(u, v) : Vector2.One - new Vector2(u, v);
                var tx = Math.Clamp((int)MathF.Floor(uv.X * size), 0, size - 1);
                var ty = Math.Clamp((int)MathF.Floor(uv.Y * size), 0, size - 1);
                var solid = alpha[ty * size + tx] >= 0.5f;
                wrong += (state == DxrApi.OmmOpaque && !solid) || (state == DxrApi.OmmTransparent && solid) ? 1 : 0;
            }

            var known = DxrOmmBaker.KnownShare(data, level);
            text.Append(string.Create(CultureInfo.InvariantCulture, $"  level {level}: {DxrOmmBaker.MicroTriangles(level) * 2} micro-triangles\n"));
            expect(wrong == 0, $"level {level}: 40,000 random hits, no settled state against the alpha test");
            expect(level == 3 ? known > 0.1 : known > 0.6, $"level {level}: {(level == 3 ? "over a tenth" : "over 60 %")} settled without any-hit (finer is better)");
        }

        var empty = DxrOmmBaker.BakeCpu(new float[16 * 16], 16, 16, 2, 1, 0.5f);
        expect(empty.All(w => w == 0), "a clear matte bakes all TRANSPARENT (state 0)");
        var full = DxrOmmBaker.BakeCpu(Enumerable.Repeat(1f, 16 * 16).ToArray(), 16, 16, 2, 1, 0.5f);
        expect(full.All(w => w == 0x55555555u), "a solid one all OPAQUE (state 1 in every 2 bits)");
        var faded = DxrOmmBaker.BakeCpu(Enumerable.Repeat(1f, 16 * 16).ToArray(), 16, 16, 2, 0.25f, 0.5f);
        expect(faded.All(w => w == 0), "the clip's opacity counts: a solid matte at 25 % is below the cut");
    }

    private static unsafe void Instances(Action<bool, string> expect)
    {
        var scene = DxrScene.ForCanvas(1920, 1080, 77);
        var a = scene.Add(DxrPlaneMath.Plane(DxrPlaneMath.Layer(600, 400, 640, 360, pitchDegrees: 30, lift: 50), 80, 640, 360));
        var b = scene.Add(DxrPlaneMath.Plane(DxrPlaneMath.Layer(1300, 700, 400, 200, yawDegrees: -20, lift: 120), 81, 400, 200, opacity: 0.5f));
        expect(a == 1 && b == 2 && scene.Count == 3, "plane 0 is the canvas, the clips follow");
        for (var i = 0; i < DxrScene.MaxPlanes; i++)
            scene.Add(scene.Planes[1]);
        expect(scene.Count == DxrScene.MaxPlanes, $"a scene holds at most {DxrScene.MaxPlanes} planes; a clip past them is drawn without raytracing");

        var instances = new InstanceDesc[scene.Count];
        scene.WriteInstances(instances, effectPlane: 1, blasOf: i => 0x1000u * (ulong)(i + 1));
        expect(instances.Select((d, i) => d.Id == i).All(x => x), "each instance's id is its plane (the shaders index the planes with it)");
        expect(instances[1].Mask == 0x02 && instances.Where((_, i) => i != 1).All(d => d.Mask == 0x01), "the effect's plane is SELF (0x02), every other OTHERS (0x01)");
        expect((instances[0].Flags & DxrApi.InstanceForceOpaque) != 0 && (instances[1].Flags & DxrApi.InstanceForceOpaque) == 0,
            "the canvas is forced opaque; a clip is not, so its alpha is tested");
        expect(instances.All(d => (d.Flags & DxrApi.InstanceCullDisable) != 0), "every plane is double-sided");
        expect(instances[2].AccelerationStructure == 0x3000, "each instance points at its plane's BLAS");

        // The transform takes the unit quad onto the plane: (1, 0) to Origin + U, (0, 1) to Origin + V.
        var p = scene.Planes[1];
        var m = new float[12];
        for (var k = 0; k < 12; k++)
            m[k] = instances[1].Transform[k];
        Vector3 Apply(Vector3 v) => new(m[0] * v.X + m[1] * v.Y + m[2] * v.Z + m[3], m[4] * v.X + m[5] * v.Y + m[6] * v.Z + m[7], m[8] * v.X + m[9] * v.Y + m[10] * v.Z + m[11]);
        expect(Vector3.Distance(Apply(Vector3.Zero), p.Origin) < 1e-3 && Vector3.Distance(Apply(Vector3.UnitX), p.Origin + p.AxisU) < 1e-3
            && Vector3.Distance(Apply(Vector3.UnitY), p.Origin + p.AxisV) < 1e-3, "the 3x4 transform lays the unit quad on the plane");
        expect(Math.Abs(p.Origin.Z + p.AxisU.Z / 2 + p.AxisV.Z / 2 + 50) < 1e-3, "a clip lifted 50 px has its centre 50 px in front of the canvas");

        scene.WriteInstances(instances, effectPlane: 2, blasOf: _ => 0, disableOmms: true);
        expect(instances[2].Mask == 0x02 && instances[1].Mask == 0x01, "another pass, another SELF");
        expect(instances.All(d => (d.Flags & DxrApi.InstanceDisableOmms) != 0), "with OMMs distrusted every instance turns them off");

        var c = scene.Constants(new DxrEffect { Kind = DxrEffectKind.Volume, Plane = 2 }, 24, 9, 10, 11, 12);
        expect(c.Kind == 3 && c.EffectPlane == 2 && c.Samples == 24 && c.PlaneCount == scene.Count && c.BackdropSrv == 77, "the constants name the pass's kind, plane, rays and views");
        expect(Math.Abs(c.Camera.Z + scene.Focal) < 1e-3 && Math.Abs(c.Camera.X - 960) < 1e-3, "the eye sits on the canvas's centre line, a focal length in front");
    }

    private static void Cards(Action<bool, string> expect)
    {
        var cards = EffectRegistry.RaytracedEffects.Select(EffectRegistry.Find).ToList();
        expect(cards.All(d => d is not null), "the four raytraced cards are in the registry");
        var definitions = cards.Select(d => d!).ToList();
        expect(definitions.Select(d => d.Name).SequenceEqual(["Raytraced Shadows", "Raytraced Reflections", "Refractive Glass", "Volumetric Light"]), "named as an NLE names them");
        expect(definitions.All(d => d.GpuOnly && d.Once && d.GpuSlot == EffectRegistry.RaytracedSlot), "GpuOnly, one per clip, on the raytraced slot");
        expect(definitions.Select(d => d.GpuVariant).SequenceEqual([0, 1, 2, 3]), "their variants are DxrEffectKind's order");
        expect(definitions.All(d => d.GpuVariantLane == EffectRegistry.RaytracedVariantLane), "each carries its kind in its first packet's last lane");
        expect(definitions.Select(d => d.GpuPacketCount).SequenceEqual([1, 1, 1, 2]), "one packet each, two for Volumetric Light");

        static int Words(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        var labels = definitions.SelectMany(d => d.Params.Select(p => p.Label)).Append("Raytraced Reflections").ToList();
        expect(labels.All(l => Words(l) <= 4) && definitions.All(d => Words(d.Name) <= 4), "every label is at most four words");
        expect(definitions.SelectMany(d => d.Params).All(p => p.Tip.Length > 0 && Words(p.Tip) <= 12), "every tooltip is there, at most twelve words");
        expect(definitions.SelectMany(d => d.Params).All(p => p.Min <= p.Default && p.Default <= p.Max), "every default lies within its range");

        foreach (var definition in definitions)
        {
            var card = definition.NewEffect();
            var packets = Enumerable.Range(0, definition.GpuPacketCount).Select(i => card.EvaluateGpuPacket(0, null, i)).ToArray();
            var read = DxrEffectParams.Read(packets, plane: 1, width: 1920, height: 1080, out var effect, out var lift);
            expect(read && effect.Kind == (DxrEffectKind)definition.GpuVariant && packets.Length == DxrEffectParams.PacketsOf(effect.Kind),
                $"{definition.Name}: its packets read back as its kind");
            var detail = effect.Kind switch
            {
                DxrEffectKind.Shadow => Math.Abs(effect.Strength - 0.6f) < 1e-4 && Math.Abs(lift - 60) < 1e-3 && effect.Samples == 16
                    && Math.Abs(effect.Light.X - 576) < 1e-2 && effect.Light.Z < 0,
                DxrEffectKind.Reflect => Math.Abs(effect.Roughness - 0.15f) < 1e-4 && Math.Abs(effect.Fresnel - 0.04f) < 1e-4 && effect.Samples == 6,
                DxrEffectKind.Refract => Math.Abs(effect.IorOrDensity - 1.5f) < 1e-4 && Math.Abs(effect.ThicknessOrDepth - 60) < 1e-3 && effect.Samples == 8,
                _ => Math.Abs(lift - 120) < 1e-3 && Math.Abs(effect.Light.Z + 24) < 1e-2 && Math.Abs(effect.Anisotropy - 0.6f) < 1e-4 && effect.Samples == 32
                    && effect.LightColor.X > effect.LightColor.Z,
            };
            expect(detail, $"{definition.Name}: its defaults reach the shader as set");
        }

        expect(!DxrEffectParams.Read([new GpuEffectPacket(GpuShaderSlot.ColorGrade, 0, 0, 0, 0, 0, 0, 0, 1)], 1, 64, 64, out _, out _), "another slot's packet is not a raytraced card");
        expect(new DxrEffect { Kind = DxrEffectKind.Shadow }.Stage == DxrStage.BeforeLayer && new DxrEffect { Kind = DxrEffectKind.Refract }.Stage == DxrStage.ReplacesLayer
            && new DxrEffect { Kind = DxrEffectKind.Volume }.Stage == DxrStage.AfterLayer, "the shadow goes under the clip, the glass is the clip, light goes over it");
    }

    // ----- The CPU reference -----

    private static DxrReference.Texture Flat(int w, int h, Float4 c) => new(Enumerable.Repeat(c, w * h).ToArray(), w, h);

    private static void Physics(Action<bool, string> expect)
    {
        const int w = 48, h = 32;
        var canvas = new DxrReference.Texture(Enumerable.Range(0, w * h).Select(i => new Float4((i % w) / (float)w, 0.5f, (i / w) / (float)h, 1)).ToArray(), w, h);
        var solid = Flat(8, 8, new Float4(0.2f, 0.4f, 0.9f, 1));

        // A floating opaque square under a light straight above it: its shadow is under it, with a penumbra only from an area light.
        DxrScene Floating(float pitch = 0, float lift = 10, float size = 12)
        {
            var scene = DxrScene.ForCanvas(w, h, 0);
            scene.Add(DxrPlaneMath.Plane(DxrPlaneMath.Layer(24, 16, size, size, pitchDegrees: pitch, lift: lift), 0, 8, 8));
            return scene;
        }

        var hard = DxrReference.Shade(Floating(), [canvas, solid], new DxrEffect { Kind = DxrEffectKind.Shadow, Strength = 1, Light = new Vector3(24, 16, -60), LightRadius = 0, Samples = 8 }, 8);
        var soft = DxrReference.Shade(Floating(), [canvas, solid], new DxrEffect { Kind = DxrEffectKind.Shadow, Strength = 1, Light = new Vector3(24, 16, -60), LightRadius = 12, Samples = 32 }, 32);
        var centre = 16 * w + 24;
        expect(hard[centre].X == 0 && hard[centre].W == 1, "under the caster the canvas is in full shadow, its alpha kept");
        expect(hard[2 * w + 2] == canvas.Texels[2 * w + 2], "far from it the canvas is untouched");
        static float Lit(Float4 shaded, Float4 under) => under.Y > 0 ? shaded.Y / under.Y : 1;
        expect(hard.Select((p, i) => Lit(p, canvas.Texels[i])).All(s => s < 1e-6 || s > 1 - 1e-6), "a point light casts a hard edge (fully lit or fully dark)");
        expect(soft.Select((p, i) => Lit(p, canvas.Texels[i])).Count(s => s is > 0.05f and < 0.95f) > 20, "an area light casts a penumbra");

        // A mirror leaning back reflects the canvas: the pixel gains exactly the texel the mirrored ray meets.
        var mirrorScene = Floating(pitch: 60, lift: 6, size: 20);
        var mirror = DxrReference.Shade(mirrorScene, [canvas, solid], new DxrEffect { Kind = DxrEffectKind.Reflect, Strength = 1, Roughness = 0, Fresnel = 1, Samples = 1 }, 1);
        var gained = mirror.Select((p, i) => p.X + p.Y + p.Z - canvas.Texels[i].X - canvas.Texels[i].Y - canvas.Texels[i].Z).Count(g => g > 0.1f);
        expect(gained > 10, "a mirror leaning back shows the picture under it");
        var eye = mirrorScene.Eye;
        var d = Vector3.Normalize(new Vector3(24.5f, 16.5f, 0) - eye);
        var plane = mirrorScene.Planes[1];
        DxrReference.Intersect(plane, eye, d, 0, 1e30f, out var t, out _);
        var n = plane.Normal;
        n = Vector3.Dot(n, d) > 0 ? -n : n;
        var r = Vector3.Reflect(d, n);
        var from = eye + d * t + n * 0.05f;
        var hit = DxrReference.Intersect(mirrorScene.Planes[0], from, r, DxrReference.TMin, 1e30f, out _, out var uv);
        var want = hit ? canvas.Texels[Math.Clamp((int)(uv.Y * h), 0, h - 1) * w + Math.Clamp((int)(uv.X * w), 0, w - 1)] : Float4.Zero;
        var got = mirror[16 * w + 24] - canvas.Texels[16 * w + 24];
        expect(hit && Math.Abs(got.X - want.X) < 1e-4 && Math.Abs(got.Z - want.Z) < 1e-4, "the mirrored ray's texel, to the last bit of the reference");

        // Glass: index 1 and no thickness changes nothing head-on; thick glass at an angle shifts the picture (Snell's law).
        var clear = DxrReference.Shade(Floating(), [canvas, solid], new DxrEffect { Kind = DxrEffectKind.Refract, IorOrDensity = 1, ThicknessOrDepth = 0, Roughness = 0, PictureMix = 0, Samples = 1 }, 1);
        expect((clear[centre] - canvas.Texels[centre]).Length() < 2e-3, "glass of index 1 is invisible head-on");
        var thick = DxrReference.Shade(Floating(pitch: 50), [canvas, solid], new DxrEffect { Kind = DxrEffectKind.Refract, IorOrDensity = 1.5f, ThicknessOrDepth = 12, Roughness = 0, PictureMix = 0, Samples = 1 }, 1);
        var thin = DxrReference.Shade(Floating(pitch: 50), [canvas, solid], new DxrEffect { Kind = DxrEffectKind.Refract, IorOrDensity = 1, ThicknessOrDepth = 12, Roughness = 0, PictureMix = 0, Samples = 1 }, 1);
        expect(Math.Abs(thick[centre].Z - thin[centre].Z) > 1e-3, "thick tilted glass of index 1.5 shifts what lies behind it; index 1 does not bend");

        // Light shafts: a light behind a solid clip is hidden from the eye's medium in front of it; through a clear clip it shines.
        var clearPlane = Flat(8, 8, Float4.Zero);
        var volume = new DxrEffect { Kind = DxrEffectKind.Volume, Strength = 1, IorOrDensity = 1, ThicknessOrDepth = 20, Light = new Vector3(24, 16, -4), Falloff = 32, Anisotropy = 0.5f, Samples = 16 };
        var blocked = DxrReference.Shade(Floating(lift: 10, size: 40), [canvas, solid], volume, 16);
        var open = DxrReference.Shade(Floating(lift: 10, size: 40), [canvas, clearPlane], volume, 16);
        float Glow(Float4[] image) => image.Select((p, i) => p.X - canvas.Texels[i].X).Sum();
        expect(Glow(open) > Glow(blocked) && Glow(blocked) > 0, "a clear clip lets the shafts through; a solid one still glows behind it, less");
        expect(open.All(p => p.W <= 1 && p.X >= 0), "added light keeps premultiplied alpha valid");
    }

    // ----- Real devices -----

    private static void GpuParity(Action<bool, string> expect)
    {
        // D3D12 WARP: every Windows PC has it, so the compute rung's pixels and the GPU bake are proven everywhere.
        IReadOnlyList<DxrSelfTest.Result> warp = [];
        string? why = null;
        try
        {
            using var gpu = Dx12Device.Create(new Dx12DeviceOptions { ForceWarp = true, AllowWarp = true, UploadRingBytes = 16L << 20 });
            var choice = DxrTiers.Choose(gpu.Capabilities);
            expect(choice.Tier == GpuRenderTier.Compute, "WARP takes the compute rung");
            warp = DxrSelfTest.Run(gpu);
            Console.WriteLine($"        WARP ({gpu.Capabilities}): {string.Join("; ", warp)}");
        }
        catch (Exception ex) when (ex is GpuException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            why = ex.Message;
        }

        expect(why is null, "a D3D12 WARP device is made" + (why is null ? "" : $" ({why})"));
        foreach (var kind in new[] { "shadow", "reflect", "refract", "volume" })
        {
            var result = warp.FirstOrDefault(r => r.Name == "dxr-compute-" + kind);
            expect(result is { Ran: true, Passed: true }, $"compute rung, {kind}: the CPU reference's pixels (mean within 1/500, under 2 % outliers)");
        }

        expect(warp.FirstOrDefault(r => r.Name == "dxr-omm-bake-gpu") is { Ran: true, Passed: true }, "the GPU OMM bake is the CPU's, word for word");

        // This PC's own GPU (Auto: the compositor's): DXR 1.1 and 1.2 against its compute rung where it runs them.
        IReadOnlyList<DxrSelfTest.Result> own = [];
        try
        {
            using var gpu = Dx12Device.Create(new Dx12DeviceOptions { AllowWarp = false, UploadRingBytes = 16L << 20 });
            own = DxrSelfTest.Run(gpu);
            Console.WriteLine($"        {gpu.AdapterName} ({gpu.Capabilities}; {DxrTiers.Choose(gpu.Capabilities).Why}): {string.Join("; ", own)}");
        }
        catch (Exception ex) when (ex is GpuException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            Console.WriteLine($"        no hardware D3D12 device: {ex.Message}");
        }

        foreach (var (prefix, rung) in new[] { ("dxr11-rayquery-", "DXR 1.1 RayQuery (WARP's included)"), ("dxr12-ser-", "DXR 1.2 SER") })
        {
            var ran = own.Concat(warp).Where(r => r.Name.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            expect(ran.All(r => !r.Ran || r.Passed), $"{rung} draws the compute rung's pixels wherever this PC runs it");
        }

        expect(own.Where(r => r.Name == "dxr12-omm-parity").All(r => !r.Ran || r.Passed), "DXR 1.2's Opacity Micromaps change no pixel, only skip any-hit");
        expect(own.Where(r => r.Name.StartsWith("dxr-compute-", StringComparison.Ordinal)).All(r => r.Passed), "and its compute rung matches the CPU too");
    }

    private static Exception? Record(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }
}
