using System.Numerics;
using Float4 = System.Numerics.Vector4;
using System.Runtime.InteropServices;

namespace HandPegApp.Compositor.Dxr;

/// <summary>The four raytraced 2.5D effects (DxrScene.hlsli DXR_*; EffectRegistry.Dxr's GpuVariant).</summary>
internal enum DxrEffectKind : uint
{
    /// <summary>A soft area shadow the clip casts on the picture under it.</summary>
    Shadow = 0,

    /// <summary>Glossy to mirror reflections of the scene on the clip.</summary>
    Reflect = 1,

    /// <summary>The clip as a slab of frosted glass refracting what lies behind it.</summary>
    Refract = 2,

    /// <summary>Light shafts through the clip's holes, scattered by a medium in front of the picture.</summary>
    Volume = 3,
}

/// <summary>When the host applies an effect, relative to drawing its clip (the compositor's layer loop).</summary>
internal enum DxrStage
{
    /// <summary>On the composite under the clip, before the clip is drawn over it (the shadow).</summary>
    BeforeLayer,

    /// <summary>Instead of drawing the clip (the glass draws it).</summary>
    ReplacesLayer,

    /// <summary>On the composite after the clip is drawn (reflections, light shafts).</summary>
    AfterLayer,
}

/// <summary>A plane of the scene (DxrScene.hlsli DxrPlane, 64 bytes): a parallelogram, its texture and its alpha test.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DxrPlane
{
    public const uint FlagOpaque = 1, FlagCanvas = 2;

    public Vector3 Origin;
    public uint Texture;
    public Vector3 AxisU;
    public float Opacity;
    public Vector3 AxisV;
    public float AlphaCut;
    public uint Width;
    public uint Height;
    public uint Flags;
    public uint Spare;

    public readonly bool IsCanvas => (Flags & FlagCanvas) != 0;

    public readonly Vector3 Normal => Vector3.Normalize(Vector3.Cross(AxisU, AxisV));
}

/// <summary>The b0 constants of every tier (DxrScene.hlsli DxrConstants, 128 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DxrConstants
{
    public Float4 Camera, Light, LightColor, Shape, Extra;
    public uint PlaneCount, EffectPlane, Samples, Kind;
    public uint PlanesSrv, SceneSrv, BackdropSrv, OutputUav;
    public uint Width, Height, Seed, Spare;
}

/// <summary>
/// One raytraced effect on one plane, in world units (canvas pixels). Built from a card's packets by <see cref="DxrEffectParams"/>;
/// the defaults are a visible starting point.
/// </summary>
internal sealed record DxrEffect
{
    public DxrEffectKind Kind { get; init; }

    /// <summary>The plane of the scene the card is on (never 0, the canvas).</summary>
    public int Plane { get; init; } = 1;

    public float Strength { get; init; } = 0.6f;

    /// <summary>0 mirror / clear glass, 1 the widest cone.</summary>
    public float Roughness { get; init; }

    /// <summary>The glass's index of refraction, or the medium's density.</summary>
    public float IorOrDensity { get; init; } = 1.5f;

    /// <summary>The glass's thickness, or the medium's depth in front of the canvas (pixels).</summary>
    public float ThicknessOrDepth { get; init; } = 60;

    /// <summary>Reflectance at normal incidence (Schlick's F0) of a reflecting clip.</summary>
    public float Fresnel { get; init; } = 0.04f;

    /// <summary>How much of the glass clip's own picture shows on it.</summary>
    public float PictureMix { get; init; } = 0.15f;

    /// <summary>The medium's Henyey-Greenstein g: 0 even, towards 1 forward.</summary>
    public float Anisotropy { get; init; } = 0.6f;

    public Vector3 Light { get; init; }

    public float LightRadius { get; init; } = 40;

    public Vector3 LightColor { get; init; } = new(1, 0.92f, 0.78f);

    /// <summary>The distance over which a point light's power halves twice (1 / (1 + (d / falloff)^2)).</summary>
    public float Falloff { get; init; } = 1000;

    public int Samples { get; init; } = 8;

    /// <summary>The ray origin's offset from a surface, against self-intersection.</summary>
    public float Bias { get; init; } = 0.05f;

    public DxrStage Stage => Kind switch
    {
        DxrEffectKind.Shadow => DxrStage.BeforeLayer,
        DxrEffectKind.Refract => DxrStage.ReplacesLayer,
        _ => DxrStage.AfterLayer,
    };
}

/// <summary>
/// The 2.5D scene of one composite: plane 0 the canvas (the composite so far, at z = 0), then up to <see cref="MaxPlanes"/> - 1 tilted
/// clips, the eye on the canvas's centre line so the canvas maps to the output pixel for pixel. CPU only: the host fills it from the
/// layers it draws (their quads, opacity and textures); DxrRenderer uploads it, DxrReference shades it.
/// </summary>
internal sealed class DxrScene
{
    public const int MaxPlanes = 16;

    /// <summary>The vertical field of view the eye sees the canvas with (the tilt's perspective).</summary>
    public const float DefaultFieldOfViewDegrees = 30;

    private readonly List<DxrPlane> _planes = [];
    private readonly List<ulong> _stamps = [];

    private DxrScene(int width, int height, float fieldOfViewDegrees)
    {
        Width = Math.Max(width, 1);
        Height = Math.Max(height, 1);
        Focal = Height / 2f / MathF.Tan(Math.Clamp(fieldOfViewDegrees, 5, 120) * MathF.PI / 360f);
        Eye = new Vector3(Width / 2f, Height / 2f, -Focal);
    }

    public int Width { get; }

    public int Height { get; }

    public float Focal { get; }

    public Vector3 Eye { get; }

    public IReadOnlyList<DxrPlane> Planes => _planes;

    public int Count => _planes.Count;

    /// <summary>The planes as the GPU reads them (one upload).</summary>
    public ReadOnlySpan<DxrPlane> PlaneSpan => CollectionsMarshal.AsSpan(_planes);

    /// <summary>A plane's alpha stamp (0: unknown, its OMMs are baked again every pass).</summary>
    public ulong StampOf(int plane) => plane >= 0 && plane < _stamps.Count ? _stamps[plane] : 0;

    /// <summary>A scene of the canvas alone, its texture the backdrop SRV (premultiplied linear RGBA, width x height).</summary>
    public static DxrScene ForCanvas(int width, int height, uint backdropSrv, float fieldOfViewDegrees = DefaultFieldOfViewDegrees)
    {
        var scene = new DxrScene(width, height, fieldOfViewDegrees);
        scene._planes.Add(new DxrPlane
        {
            Origin = Vector3.Zero,
            AxisU = new Vector3(scene.Width, 0, 0),
            AxisV = new Vector3(0, scene.Height, 0),
            Texture = backdropSrv,
            Opacity = 1,
            AlphaCut = 0,
            Width = (uint)scene.Width,
            Height = (uint)scene.Height,
            Flags = DxrPlane.FlagOpaque | DxrPlane.FlagCanvas,
        });
        scene._stamps.Add(0);
        return scene;
    }

    /// <summary>
    /// Adds a clip's plane; its index, or -1 when the scene is full (the clip is drawn without raytracing). <paramref name="stamp"/>
    /// changes whenever the plane's alpha does (a still cutout keeps one; 0 for video), so DXR 1.2 rebakes its OMMs only then.
    /// </summary>
    public int Add(in DxrPlane plane, ulong stamp = 0)
    {
        if (_planes.Count >= MaxPlanes)
            return -1;
        var p = plane;
        p.Flags &= ~DxrPlane.FlagCanvas;
        p.Width = Math.Max(p.Width, 1);
        p.Height = Math.Max(p.Height, 1);
        _planes.Add(p);
        _stamps.Add(stamp);
        return _planes.Count - 1;
    }

    /// <summary>The instance mask of a plane in the pass of the effect on <paramref name="effectPlane"/> (DxrScene.hlsli DxrMaskOf).</summary>
    public static uint MaskOf(int plane, int effectPlane) => plane == effectPlane ? 0x02u : 0x01u;

    /// <summary>The constants of the pass of <paramref name="effect"/>, its samples already budgeted (DxrTiers.Samples).</summary>
    public DxrConstants Constants(DxrEffect effect, int samples, uint planesSrv, uint sceneSrv, uint outputUav, uint seed) => new()
    {
        Camera = new Float4(Eye, Focal),
        Light = new Float4(effect.Light, effect.LightRadius),
        LightColor = new Float4(effect.LightColor, effect.Falloff),
        Shape = new Float4(effect.Strength, effect.Roughness, effect.IorOrDensity, effect.ThicknessOrDepth),
        Extra = new Float4(effect.Fresnel, effect.PictureMix, effect.Anisotropy, effect.Bias),
        PlaneCount = (uint)_planes.Count,
        EffectPlane = (uint)Math.Clamp(effect.Plane, 0, _planes.Count - 1),
        Samples = (uint)Math.Max(samples, 1),
        Kind = (uint)effect.Kind,
        PlanesSrv = planesSrv,
        SceneSrv = sceneSrv,
        BackdropSrv = _planes[0].Texture,
        OutputUav = outputUav,
        Width = (uint)Width,
        Height = (uint)Height,
        Seed = seed,
    };

    /// <summary>
    /// The TLAS instances of the pass of the effect on <paramref name="effectPlane"/>: instance i is plane i (InstanceID i, the shaders'
    /// index), masked SELF or OTHERS, the canvas forced opaque, every plane double-sided. <paramref name="blasOf"/> gives a plane's
    /// BLAS; <paramref name="disableOmms"/> turns the OMMs of OMM BLASes off (any-hit alone decides, as on DXR 1.1).
    /// </summary>
    public unsafe void WriteInstances(Span<InstanceDesc> into, int effectPlane, Func<int, ulong> blasOf, bool disableOmms = false)
    {
        for (var i = 0; i < _planes.Count && i < into.Length; i++)
        {
            var p = _planes[i];
            var n = Vector3.Cross(p.AxisU, p.AxisV);
            n = n.LengthSquared() > 0 ? Vector3.Normalize(n) : Vector3.UnitZ;
            var flags = DxrApi.InstanceCullDisable | ((p.Flags & DxrPlane.FlagOpaque) != 0 ? DxrApi.InstanceForceOpaque : 0)
                | (disableOmms ? DxrApi.InstanceDisableOmms : 0);
            ref var instance = ref into[i];
            instance = default;
            instance.Transform[0] = p.AxisU.X;
            instance.Transform[1] = p.AxisV.X;
            instance.Transform[2] = n.X;
            instance.Transform[3] = p.Origin.X;
            instance.Transform[4] = p.AxisU.Y;
            instance.Transform[5] = p.AxisV.Y;
            instance.Transform[6] = n.Y;
            instance.Transform[7] = p.Origin.Y;
            instance.Transform[8] = p.AxisU.Z;
            instance.Transform[9] = p.AxisV.Z;
            instance.Transform[10] = n.Z;
            instance.Transform[11] = p.Origin.Z;
            instance.IdAndMask = (uint)i & 0xffffff | MaskOf(i, effectPlane) << 24;
            instance.ContributionAndFlags = flags << 24;
            instance.AccelerationStructure = blasOf(i);
        }
    }
}

/// <summary>A clip's plane in the scene from how the compositor lays it out.</summary>
internal static class DxrPlaneMath
{
    /// <summary>
    /// The parallelogram of a clip <paramref name="width"/> x <paramref name="height"/> pixels centred at (<paramref name="centreX"/>,
    /// <paramref name="centreY"/>), turned by <paramref name="rollDegrees"/> on the picture, then tilted by Pitch (about its horizontal
    /// axis) and Yaw (about its vertical one) as the compositor's true 3D does, floating <paramref name="lift"/> pixels in front of the
    /// canvas.
    /// </summary>
    public static (Vector3 Origin, Vector3 AxisU, Vector3 AxisV) Layer(float centreX, float centreY, float width, float height,
        float rollDegrees = 0, float pitchDegrees = 0, float yawDegrees = 0, float lift = 0)
    {
        var rotation = Matrix4x4.CreateRotationZ(rollDegrees * MathF.PI / 180)
            * Matrix4x4.CreateRotationX(pitchDegrees * MathF.PI / 180)
            * Matrix4x4.CreateRotationY(yawDegrees * MathF.PI / 180);
        var u = Vector3.TransformNormal(new Vector3(width, 0, 0), rotation);
        var v = Vector3.TransformNormal(new Vector3(0, height, 0), rotation);
        var centre = new Vector3(centreX, centreY, -lift);
        return (centre - u / 2 - v / 2, u, v);
    }

    /// <summary>A clip's plane, its texture an SRV of <paramref name="textureWidth"/> x <paramref name="textureHeight"/> texels.</summary>
    public static DxrPlane Plane((Vector3 Origin, Vector3 AxisU, Vector3 AxisV) quad, uint texture, int textureWidth, int textureHeight, float opacity = 1, float alphaCut = 0.5f) => new()
    {
        Origin = quad.Origin,
        AxisU = quad.AxisU,
        AxisV = quad.AxisV,
        Texture = texture,
        Opacity = Math.Clamp(opacity, 0, 1),
        AlphaCut = Math.Clamp(alphaCut, 1f / 256, 1),
        Width = (uint)Math.Max(textureWidth, 1),
        Height = (uint)Math.Max(textureHeight, 1),
    };
}
