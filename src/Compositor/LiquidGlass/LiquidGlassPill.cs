using HandPegApp.Models;
using HandPegApp.Services;

namespace HandPegApp.Compositor.LiquidGlass;

/// <summary>
/// The Liquid Glass caption pill's motion (Pass 6.0A): a damped spring that glides and morphs from word to word, evaluated in closed form at
/// the frame's time, so the live preview, a scrub, a seek and GpuExport all draw the same pill at the same moment (no per-frame state).
/// <para>The spring is linear, so its response to the targets stepping from word to word is the sum of one step response per word change:
/// pill(t) = target[0] + sum over k with start[k] &lt;= t of (target[k] - target[k - 1]) * S(t - start[k]), S the underdamped step
/// response (a slight overshoot is the "liquid" settle). Its velocity is the same sum of S' and drives the shader's squash and stretch.</para>
/// </summary>
public static class LiquidGlassPill
{
    /// <summary>The spring's natural angular frequency (rad/s) and damping ratio: settles in about 0.25 s with a 6 % overshoot.</summary>
    public const double Omega = 2 * Math.PI * 3.4, Zeta = 0.68;

    /// <summary>The pill's fade in at the cue's start and out at its end, seconds.</summary>
    public const double FadeSeconds = 0.12;

    /// <summary>Padding around a word's ink, as fractions of the line height (across, then up and down).</summary>
    public const double PadAcross = 0.32, PadUpDown = 0.10;

    /// <summary>A box by its centre and half size (canvas pixels; for a velocity, pixels per second).</summary>
    public readonly record struct Box(double CenterX, double CenterY, double HalfWidth, double HalfHeight)
    {
        public static Box operator +(Box a, Box b) => new(a.CenterX + b.CenterX, a.CenterY + b.CenterY, a.HalfWidth + b.HalfWidth, a.HalfHeight + b.HalfHeight);

        public static Box operator -(Box a, Box b) => new(a.CenterX - b.CenterX, a.CenterY - b.CenterY, a.HalfWidth - b.HalfWidth, a.HalfHeight - b.HalfHeight);

        public static Box operator *(Box a, double k) => new(a.CenterX * k, a.CenterY * k, a.HalfWidth * k, a.HalfHeight * k);
    }

    /// <summary>The unit step response of the spring at <paramref name="tau"/> seconds after the step (0 before it).</summary>
    public static double Step(double tau)
    {
        if (!(tau > 0))
            return 0;
        var root = Math.Sqrt(1 - Zeta * Zeta);
        var decay = Math.Exp(-Zeta * Omega * tau);
        var phase = root * Omega * tau;
        return 1 - decay * (Math.Cos(phase) + Zeta / root * Math.Sin(phase));
    }

    /// <summary>The step response's rate (per second) at <paramref name="tau"/>: 0 at the step itself, so the glide starts smoothly.</summary>
    public static double StepRate(double tau)
    {
        if (!(tau > 0))
            return 0;
        var root = Math.Sqrt(1 - Zeta * Zeta);
        return Omega / root * Math.Exp(-Zeta * Omega * tau) * Math.Sin(root * Omega * tau);
    }

    /// <summary>
    /// The pill and its velocity at <paramref name="t"/> for word targets <paramref name="targets"/> that take over at
    /// <paramref name="starts"/> (ascending; the first target holds from the cue's start). Empty spans give a zero box.
    /// </summary>
    public static (Box Pill, Box Velocity) Evaluate(ReadOnlySpan<double> starts, ReadOnlySpan<Box> targets, double t)
    {
        var count = Math.Min(starts.Length, targets.Length);
        if (count == 0)
            return default;
        var pill = targets[0];
        var velocity = default(Box);
        for (var k = 1; k < count && starts[k] <= t; k++)
        {
            var jump = targets[k] - targets[k - 1];
            pill += jump * Step(t - starts[k]);
            velocity += jump * StepRate(t - starts[k]);
        }

        return (pill, velocity);
    }

    /// <summary>The pill's opacity at <paramref name="t"/> in a cue from <paramref name="from"/> to <paramref name="to"/> (smoothstep fades).</summary>
    public static double Opacity(double from, double to, double t)
    {
        var fade = Math.Min(FadeSeconds, Math.Max(to - from, 0) / 3);
        if (fade <= 0)
            return t >= from && t < to ? 1 : 0;
        var level = Math.Min(Math.Clamp((t - from) / fade, 0, 1), Math.Clamp((to - t) / fade, 0, 1));
        return level * level * (3 - 2 * level);
    }

    /// <summary>A word's target box: its ink from <paramref name="left"/> to <paramref name="right"/> on the line from <paramref name="top"/> to <paramref name="bottom"/>, padded.</summary>
    public static Box Target(double left, double right, double top, double bottom)
    {
        var line = Math.Max(bottom - top, 1);
        var halfHeight = (bottom - top) / 2 + PadUpDown * line;
        var halfWidth = Math.Max((right - left) / 2 + PadAcross * line, halfHeight);
        return new Box((left + right) / 2, (top + bottom) / 2, halfWidth, halfHeight);
    }

    /// <summary>
    /// The scene extension of a pill (<see cref="GpuLayerExtension"/>) in the style's look: the highlight colour as the tint (linear light),
    /// refraction and dispersion from <see cref="CaptionStyle.GlassRefraction"/>, frost from <see cref="CaptionStyle.GlassFrost"/>. Sizes
    /// scale with the line height so the glass looks the same at any output size.
    /// </summary>
    public static GpuLayerExtension Extension(in Box pill, in Box velocity, CaptionStyle style, double opacity, int word, double progress, (float R, float G, float B) tint)
    {
        var refraction = Math.Clamp(style.GlassRefraction, 0, 100) / 100.0;
        var frost = Math.Clamp(style.GlassFrost, 0, 100) / 100.0;
        var halfHeight = Math.Max(pill.HalfHeight, 0.5);
        return new GpuLayerExtension
        {
            Kind = GpuLayerExtension.KindLiquidGlass,
            GlassFlags = GpuLayerExtension.GlassFlagDispersion | GpuLayerExtension.GlassFlagAdaptiveTint | GpuLayerExtension.GlassFlagStretch,
            PillCenterX = (float)pill.CenterX,
            PillCenterY = (float)pill.CenterY,
            PillHalfWidth = (float)Math.Max(pill.HalfWidth, 0.5),
            PillHalfHeight = (float)halfHeight,
            PillCornerRadius = (float)halfHeight,
            PillVelocityX = (float)velocity.CenterX,
            PillVelocityY = (float)velocity.CenterY,
            RefractiveIndex = (float)(1 + 0.5 * refraction),
            LensDepth = (float)(halfHeight * 0.9),
            Dispersion = (float)(0.6 * refraction),
            FresnelRim = 0.85f,
            Specular = 0.55f,
            LightAngle = -0.6f,
            FrostMip = (float)(frost * 4),
            TintR = tint.R,
            TintG = tint.G,
            TintB = tint.B,
            TintStrength = 0.16f,
            LumaAdapt = 0.7f,
            Opacity = (float)Math.Clamp(opacity, 0, 1),
            WordIndex = word,
            WordProgress = (float)Math.Clamp(progress, 0, 1),
        };
    }

    /// <summary>sRGB-encoded 0..255 to linear light (the glass works in linear FP16).</summary>
    public static float Linear(byte encoded)
    {
        var c = encoded / 255.0;
        return (float)(c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4));
    }
}
