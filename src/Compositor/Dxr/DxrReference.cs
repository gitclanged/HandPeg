using System.Numerics;
using Float4 = System.Numerics.Vector4;

namespace HandPegApp.Compositor.Dxr;

/// <summary>
/// The raytraced effects on the CPU (Pass 6.0A, lane L4): DxrScene.hlsli and DxrShade.hlsli statement for statement, with the compute
/// rung's exact plane test, so every GPU rung is held to it (DxrSelfTest, the dxr-* goldens). Slow and allocation-free per pixel; for
/// tests only. Textures are premultiplied linear RGBA, one per plane (plane 0 the canvas), as the GPU reads them (half-quantized).
/// </summary>
internal static class DxrReference
{
    public const float TMin = 0.001f, TMax = 1e30f;
    private const float Pi = 3.14159265f;

    /// <summary>A plane's texture: its texels, row by row.</summary>
    public sealed record Texture(Float4[] Texels, int Width, int Height);

    // ----- Sampling -----

    public static uint Hash(uint x)
    {
        x ^= x >> 16;
        x *= 0x7feb352du;
        x ^= x >> 15;
        x *= 0x846ca68bu;
        x ^= x >> 16;
        return x;
    }

    public static uint PixelSeed(int x, int y, uint frame) => Hash((uint)x ^ Hash((uint)y ^ Hash(frame)));

    public static uint ReverseBits(uint i)
    {
        i = (i >> 1 & 0x55555555u) | (i & 0x55555555u) << 1;
        i = (i >> 2 & 0x33333333u) | (i & 0x33333333u) << 2;
        i = (i >> 4 & 0x0f0f0f0fu) | (i & 0x0f0f0f0fu) << 4;
        i = (i >> 8 & 0x00ff00ffu) | (i & 0x00ff00ffu) << 8;
        return i >> 16 | i << 16;
    }

    public static Vector2 Sample(uint i, uint n, uint seed)
    {
        var s = new Vector2((i + 0.5f) / n, ReverseBits(i) * 2.3283064365386963e-10f);
        var shift = new Vector2(seed & 0xffffu, seed >> 16) * (1f / 65536f);
        var sum = s + shift;
        return sum - new Vector2(MathF.Floor(sum.X), MathF.Floor(sum.Y));
    }

    // ----- Geometry -----

    public static bool Intersect(in DxrPlane p, Vector3 o, Vector3 d, float tMin, float tMax, out float t, out Vector2 uv)
    {
        t = -1;
        uv = default;
        var n = Vector3.Cross(p.AxisU, p.AxisV);
        var facing = Vector3.Dot(n, d);
        if (MathF.Abs(facing) < 1e-12f)
            return false;
        t = Vector3.Dot(n, p.Origin - o) / facing;
        if (!(t > tMin && t < tMax))
            return false;
        var x = o + d * t - p.Origin;
        float uu = Vector3.Dot(p.AxisU, p.AxisU), uw = Vector3.Dot(p.AxisU, p.AxisV), ww = Vector3.Dot(p.AxisV, p.AxisV);
        float xu = Vector3.Dot(x, p.AxisU), xw = Vector3.Dot(x, p.AxisV);
        var det = uu * ww - uw * uw;
        uv = new Vector2(ww * xu - uw * xw, uu * xw - uw * xu) / det;
        return uv.X >= 0 && uv.Y >= 0 && uv.X <= 1 && uv.Y <= 1;
    }

    public static Float4 Texel(in DxrPlane p, Texture texture, Vector2 uv)
    {
        var x = Math.Clamp((int)MathF.Floor(uv.X * p.Width), 0, (int)p.Width - 1);
        var y = Math.Clamp((int)MathF.Floor(uv.Y * p.Height), 0, (int)p.Height - 1);
        x = Math.Min(x, texture.Width - 1);
        y = Math.Min(y, texture.Height - 1);
        return texture.Texels[y * texture.Width + x] * p.Opacity;
    }

    public static bool SolidAt(in DxrPlane p, Texture texture, Vector2 uv) => (p.Flags & DxrPlane.FlagOpaque) != 0 || Texel(p, texture, uv).W >= p.AlphaCut;

    // ----- The scene a pass sees -----

    private readonly ref struct Pass(DxrScene scene, IReadOnlyList<Texture> textures, int effect)
    {
        public readonly DxrScene Scene = scene;
        public readonly IReadOnlyList<Texture> Textures = textures;
        public readonly int Effect = effect;

        public uint MaskOf(int plane) => DxrScene.MaskOf(plane, Effect);

        public bool Trace(Vector3 o, Vector3 d, float tMax, uint mask, out int plane, out Vector2 uv)
        {
            plane = 0;
            uv = default;
            var best = tMax;
            var hit = false;
            for (var i = 0; i < Scene.Count; i++)
            {
                if ((MaskOf(i) & mask) == 0)
                    continue;
                var p = Scene.Planes[i];
                if (Intersect(p, o, d, TMin, best, out var t, out var at) && SolidAt(p, Textures[i], at))
                    (best, plane, uv, hit) = (t, i, at, true);
            }

            return hit;
        }

        public bool Occluded(Vector3 o, Vector3 d, float tMax, uint mask)
        {
            for (var i = 0; i < Scene.Count; i++)
            {
                if ((MaskOf(i) & mask) == 0)
                    continue;
                var p = Scene.Planes[i];
                if (Intersect(p, o, d, TMin, tMax, out _, out var at) && SolidAt(p, Textures[i], at))
                    return true;
            }

            return false;
        }

        public Float4 Gather(Vector3 o, Vector3 d) =>
            Trace(o, d, TMax, 0x01, out var plane, out var uv) ? Texel(Scene.Planes[plane], Textures[plane], uv) : Float4.Zero;
    }

    private static void Basis(Vector3 n, out Vector3 t, out Vector3 b)
    {
        var s = n.Z >= 0 ? 1f : -1f;
        var a = -1f / (s + n.Z);
        var c = n.X * n.Y * a;
        t = new Vector3(1f + s * n.X * n.X * a, s * c, -s * n.X);
        b = new Vector3(c, s + n.Y * n.Y * a, -n.Y);
    }

    private static Vector3 Cone(Vector3 axis, Vector2 s, float cosMax)
    {
        var cosT = 1 - s.X * (1 - cosMax);
        var sinT = MathF.Sqrt(Math.Clamp(1 - cosT * cosT, 0, 1));
        var phi = 2 * Pi * s.Y;
        Basis(axis, out var t, out var b);
        return Vector3.Normalize(t * (sinT * MathF.Cos(phi)) + b * (sinT * MathF.Sin(phi)) + axis * cosT);
    }

    private static float Schlick(float f0, float cosI) => f0 + (1 - f0) * MathF.Pow(1 - cosI, 5);

    private static Vector3 Refract(Vector3 i, Vector3 n, float eta)
    {
        var cosI = Vector3.Dot(n, i);
        var k = 1 - eta * eta * (1 - cosI * cosI);
        return k < 0 ? Vector3.Zero : eta * i - (eta * cosI + MathF.Sqrt(k)) * n;
    }

    private static Float4 Add(Float4 b, Vector3 add)
    {
        var rgb = new Vector3(b.X, b.Y, b.Z) + add;
        return new Float4(rgb, Math.Clamp(MathF.Max(b.W, MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z))), 0, 1));
    }

    // ----- The effects -----

    /// <summary>The whole output of one pass: <paramref name="effect"/> with <paramref name="samples"/> samples and frame seed <paramref name="frameSeed"/>.</summary>
    public static Float4[] Shade(DxrScene scene, IReadOnlyList<Texture> textures, DxrEffect effect, int samples, uint frameSeed = 0)
    {
        var output = new Float4[scene.Width * scene.Height];
        var c = scene.Constants(effect, samples, 0, 0, 0, frameSeed);
        for (var y = 0; y < scene.Height; y++)
        {
            for (var x = 0; x < scene.Width; x++)
                output[y * scene.Width + x] = Pixel(new Pass(scene, textures, (int)c.EffectPlane), c, x, y);
        }

        return output;
    }

    private static Float4 Pixel(in Pass pass, in DxrConstants k, int px, int py)
    {
        var canvas = pass.Textures[0];
        var b = canvas.Texels[Math.Min(py, canvas.Height - 1) * canvas.Width + Math.Min(px, canvas.Width - 1)];
        var n = Math.Max(k.Samples, 1u);
        var seed = PixelSeed(px, py, k.Seed);
        var eye = new Vector3(k.Camera.X, k.Camera.Y, k.Camera.Z);
        var d = Vector3.Normalize(new Vector3(px + 0.5f, py + 0.5f, 0) - eye);
        var light = new Vector3(k.Light.X, k.Light.Y, k.Light.Z);

        if (k.Kind == (uint)DxrEffectKind.Shadow)
        {
            var x = new Vector3(px + 0.5f, py + 0.5f, 0);
            var hidden = 0u;
            for (var i = 0u; i < n; i++)
            {
                var s = Sample(i, n, seed);
                var r = MathF.Sqrt(s.X) * k.Light.W;
                var phi = 2 * Pi * s.Y;
                var toLight = light + new Vector3(r * MathF.Cos(phi), r * MathF.Sin(phi), 0) - x;
                var dist = toLight.Length();
                if (dist > 0 && pass.Occluded(x, toLight / dist, dist, 0x02))
                    hidden++;
            }

            var shadow = Math.Clamp(k.Shape.X * hidden / n, 0, 1);
            return new Float4(b.X * (1 - shadow), b.Y * (1 - shadow), b.Z * (1 - shadow), b.W);
        }

        if (k.Kind == (uint)DxrEffectKind.Volume)
        {
            var tCanvas = -eye.Z / d.Z;
            var tStart = Math.Clamp((-k.Shape.W - eye.Z) / d.Z, 0f, tCanvas);
            var span = tCanvas - tStart;
            var jitter = (seed & 0xffffu) * (1f / 65536f);
            var g = k.Extra.Z;
            var sum = 0f;
            for (var i = 0u; i < n; i++)
            {
                var p = eye + d * (tStart + (i + jitter) * span / n);
                var toLight = light - p;
                var dist = toLight.Length();
                if (dist <= 0)
                    continue;
                var l = toLight / dist;
                if (pass.Occluded(p, l, dist, 0x02))
                    continue;
                var phase = (1 - g * g) / MathF.Pow(MathF.Max(1 + g * g - 2 * g * Vector3.Dot(d, l), 1e-4f), 1.5f);
                var fall = dist / MathF.Max(k.LightColor.W, 1e-3f);
                sum += phase / (1 + fall * fall);
            }

            return Add(b, new Vector3(k.LightColor.X, k.LightColor.Y, k.LightColor.Z) * (k.Shape.X * k.Shape.Z * sum / n));
        }

        var e = pass.Scene.Planes[pass.Effect];
        if (!Intersect(e, eye, d, 0, TMax, out var hitT, out var uv))
            return b;
        var own = Texel(e, pass.Textures[pass.Effect], uv);
        if (own.W <= 0)
            return b;
        var normal = Vector3.Normalize(Vector3.Cross(e.AxisU, e.AxisV));
        normal = Vector3.Dot(normal, d) > 0 ? -normal : normal;
        var at = eye + d * hitT;
        var cosI = Math.Clamp(-Vector3.Dot(d, normal), 0, 1);
        var gathered = Float4.Zero;

        if (k.Kind == (uint)DxrEffectKind.Reflect)
        {
            var mirror = d - 2 * Vector3.Dot(normal, d) * normal;
            var cosMax = MathF.Cos(k.Shape.Y * (Pi / 4));
            var from = at + normal * k.Extra.W;
            for (var i = 0u; i < n; i++)
            {
                var r = Cone(mirror, Sample(i, n, seed), cosMax);
                gathered += pass.Gather(from, Vector3.Dot(r, normal) > 0 ? r : mirror);
            }

            var kr = k.Shape.X * Schlick(k.Extra.X, cosI) * own.W;
            return Add(b, new Vector3(gathered.X, gathered.Y, gathered.Z) * (kr / n));
        }

        var ior = MathF.Max(k.Shape.Z, 1f);
        var inside = Refract(d, normal, 1 / ior);
        if (Vector3.Dot(inside, inside) <= 0)
            inside = d;
        var travel = k.Shape.W / MathF.Max(-Vector3.Dot(inside, normal), 1e-4f);
        if (inside.Z > 1e-6f)
            travel = MathF.Min(travel, MathF.Max(-at.Z / inside.Z - k.Extra.W, 0f));
        var exitAt = at + inside * travel;
        var cosCone = MathF.Cos(k.Shape.Y * (Pi / 8));
        for (var i = 0u; i < n; i++)
            gathered += pass.Gather(exitAt, Cone(d, Sample(i, n, seed), cosCone));
        var f0 = (ior - 1) / (ior + 1);
        var transmit = 1 - Schlick(f0 * f0, cosI);
        var picture = new Vector3(own.X, own.Y, own.Z) / MathF.Max(own.W, 1e-4f);
        var glass = new Vector3(gathered.X, gathered.Y, gathered.Z) * (transmit * (1 - k.Extra.Y) / n) + picture * k.Extra.Y;
        var a = own.W;
        return new Float4(new Vector3(b.X, b.Y, b.Z) * (1 - a) + glass * a, b.W * (1 - a) + a);
    }
}
