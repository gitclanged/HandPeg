#if INCLUDE_CORRIDORKEY
using System.IO;
using HandPegApp.Compositor.AiBridge;
using Float3 = System.Numerics.Vector3;

namespace HandPegApp.Compositor.CorridorKey;

/// <summary>Configuration for the build-gated CorridorKey 2.0 neural green-screen engine (Debug/Preview builds only).</summary>
internal sealed record CorridorKeyConfig
{
    public const string ModelFileName = "CorridorKey2.onnx";
    public const int DefaultMaxSide = 1024;

    /// <summary>Convert sRGB inputs to linear light prior to inference (CorridorKey 2.0 linear color contract).</summary>
    public bool LinearSpace { get; init; } = true;

    /// <summary>Request despilled foreground RGB output in addition to continuous alpha when the model exports both.</summary>
    public bool OutputDespilledForeground { get; init; } = true;

    /// <summary>Supply clean-plate RGB alongside the foreground frame when available.</summary>
    public bool UseCleanPlate { get; init; } = true;

    /// <summary>Despill strength hint forwarded to the worker (0..1).</summary>
    public float DespillHint { get; init; } = 1.0f;

    /// <summary>Edge detail sharpness bias forwarded to the worker (0.25..4.0).</summary>
    public float EdgeSharpness { get; init; } = 1.0f;

    /// <summary>Fall back to StudioKeyerPass optical clean-plate keying if the worker or ONNX model is unavailable.</summary>
    public bool FallbackToStudioKeyer { get; init; } = true;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);

    public static CorridorKeyConfig Default { get; } = new();
}

/// <summary>Result of one CorridorKey 2.0 frame evaluation.</summary>
internal sealed record CorridorKeyFrameOutput(
    int Width,
    int Height,
    byte[] AlphaMatte,
    byte[]? DespilledRgb24,
    double InferenceMilliseconds,
    bool UsedFallback,
    string StatusMessage);

/// <summary>
/// Build-gated CorridorKey 2.0 integration host (Pass 6.0C).
/// Completely excluded from public Release builds via #if INCLUDE_CORRIDORKEY and MSBuild IncludeCorridorKey=false so zero
/// CorridorKey UI hooks, model manifests, or branding ever ship in public Release binaries.
/// </summary>
internal static class CorridorKeyEngine
{
    /// <summary>Dedicated AiWorker job kind owned by tools\AiWorker\CorridorKeyHandler.cs (compiled only under INCLUDE_CORRIDORKEY).</summary>
    public const AiJobKind CorridorKeyJobKind = (AiJobKind)13;

    /// <summary>Flag bits carried in AiJobSlot.Flags (high byte; low 24 bits hold ring generation).</summary>
    [Flags]
    public enum JobFlags : int
    {
        None = 0,
        LinearSpace = 1 << 24,
        OutputForegroundRgb = 1 << 25,
        HasCleanPlate = 1 << 26,
    }

    /// <summary>True when CorridorKey2.onnx is installed in <paramref name="folder"/> (default deps\models).</summary>
    public static bool IsModelInstalled(string? folder = null)
    {
        var path = Path.Combine(folder ?? AiModels.Folder, CorridorKeyConfig.ModelFileName);
        return new FileInfo(path) is { Exists: true, Length: > 0 };
    }

    /// <summary>IEC 61966-2-1 sRGB to linear light.</summary>
    public static float SrgbToLinear(float c)
    {
        c = Math.Clamp(c, 0f, 1f);
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    /// <summary>IEC 61966-2-1 linear light to sRGB.</summary>
    public static float LinearToSrgb(float c)
    {
        c = Math.Clamp(c, 0f, 1f);
        return c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
    }

    /// <summary>Packs RGB24 foreground and optional RGB24 clean plate into a contiguous worker payload.</summary>
    public static byte[] PackPayload(ReadOnlySpan<byte> fgRgb24, ReadOnlySpan<byte> cleanPlateRgb24, int width, int height)
    {
        var fgBytes = checked(width * height * 3);
        if (fgRgb24.Length < fgBytes)
            throw new ArgumentException("Foreground RGB24 buffer is smaller than width * height * 3.", nameof(fgRgb24));

        var hasPlate = cleanPlateRgb24.Length >= fgBytes;
        var payload = new byte[hasPlate ? fgBytes * 2 : fgBytes];
        fgRgb24[..fgBytes].CopyTo(payload);
        if (hasPlate)
            cleanPlateRgb24[..fgBytes].CopyTo(payload.AsSpan(fgBytes, fgBytes));
        return payload;
    }

    /// <summary>
    /// Runs CorridorKey 2.0 via <paramref name="host"/> (HandPeg.AiWorker.exe). If the model or worker is unavailable and
    /// <see cref="CorridorKeyConfig.FallbackToStudioKeyer"/> is enabled, evaluates an optical clean-plate key using
    /// <see cref="StudioKeyerPass"/> so preview never stalls.
    /// </summary>
    public static async Task<CorridorKeyFrameOutput> InferAsync(
        IAiWorkerHost host,
        byte[] fgRgb24,
        byte[]? cleanPlateRgb24,
        int width,
        int height,
        CorridorKeyConfig? config = null,
        StudioKeyerSettings? fallbackSettings = null,
        CancellationToken cancel = default)
    {
        var cfg = config ?? CorridorKeyConfig.Default;
        var expectedRgb = checked(width * height * 3);
        if (width < 2 || height < 2 || fgRgb24.Length < expectedRgb)
            throw new ArgumentException("Invalid CorridorKey frame dimensions or buffer length.");

        var hasPlate = cfg.UseCleanPlate && cleanPlateRgb24 is { Length: >= 1 } && cleanPlateRgb24.Length >= expectedRgb;
        var payload = PackPayload(fgRgb24, hasPlate ? cleanPlateRgb24 : ReadOnlySpan<byte>.Empty, width, height);

        if (payload.Length <= AiControlLayout.PayloadWindowBytes)
        {
            var flags = (cfg.LinearSpace ? JobFlags.LinearSpace : JobFlags.None)
                | (cfg.OutputDespilledForeground ? JobFlags.OutputForegroundRgb : JobFlags.None)
                | (hasPlate ? JobFlags.HasCleanPlate : JobFlags.None);

            var request = new AiJobRequest(
                Kind: CorridorKeyJobKind,
                Width: width,
                Height: height,
                Param0: Math.Clamp(cfg.DespillHint, 0f, 1f),
                Param1: Math.Clamp(cfg.EdgeSharpness, 0.25f, 4f),
                Input: payload,
                Flags: (int)flags);

            var result = await host.RunAsync(request, cfg.Timeout, cancel).ConfigureAwait(false);
            var matteBytes = width * height;
            if (result.Status == AiJobStatus.Done && result.Output.Length >= matteBytes)
            {
                var span = result.Output.Span;
                var alpha = span[..matteBytes].ToArray();
                byte[]? fgOut = span.Length >= matteBytes + expectedRgb
                    ? span.Slice(matteBytes, expectedRgb).ToArray()
                    : null;
                return new CorridorKeyFrameOutput(width, height, alpha, fgOut, result.InferenceMilliseconds, UsedFallback: false, result.Message);
            }

            if (!cfg.FallbackToStudioKeyer)
                return new CorridorKeyFrameOutput(width, height, new byte[matteBytes], null, result.InferenceMilliseconds, UsedFallback: false, result.Message);
        }

        return EvaluateOpticalFallback(fgRgb24, hasPlate ? cleanPlateRgb24 : null, width, height, fallbackSettings ?? StudioKeyerSettings.Default);
    }

    /// <summary>Deterministic StudioKeyerPass clean-plate optical fallback when CorridorKey2.onnx is not installed.</summary>
    public static CorridorKeyFrameOutput EvaluateOpticalFallback(
        ReadOnlySpan<byte> fgRgb24,
        ReadOnlySpan<byte> cleanPlateRgb24,
        int width,
        int height,
        StudioKeyerSettings settings)
    {
        var count = width * height;
        var alpha = new byte[count];
        var despilled = new byte[count * 3];
        var constants = StudioKeyerConstants.From(settings, width, height);
        var usePlate = cleanPlateRgb24.Length >= count * 3;
        const float inv = 1f / 255f;

        for (var i = 0; i < count; i++)
        {
            var p = i * 3;
            var fg = new Float3(fgRgb24[p] * inv, fgRgb24[p + 1] * inv, fgRgb24[p + 2] * inv);
            var plate = usePlate
                ? new Float3(cleanPlateRgb24[p] * inv, cleanPlateRgb24[p + 1] * inv, cleanPlateRgb24[p + 2] * inv)
                : settings.KeyColor;

            var rawAlpha = StudioKeyerPass.EvaluateCleanPlateAlpha(fg, plate, constants, settings.BlueScreen, usePlate, out _);
            var shaped = StudioKeyerPass.ShapeMatte(rawAlpha, constants);
            var cleanFg = StudioKeyerPass.EvaluateDespill(fg, shaped, constants, settings.BlueScreen, out _);

            alpha[i] = (byte)Math.Clamp((int)MathF.Round(shaped * 255f), 0, 255);
            despilled[p] = (byte)Math.Clamp((int)MathF.Round(cleanFg.X * 255f), 0, 255);
            despilled[p + 1] = (byte)Math.Clamp((int)MathF.Round(cleanFg.Y * 255f), 0, 255);
            despilled[p + 2] = (byte)Math.Clamp((int)MathF.Round(cleanFg.Z * 255f), 0, 255);
        }

        return new CorridorKeyFrameOutput(width, height, alpha, despilled, 0.0, UsedFallback: true, "StudioKeyer optical fallback.");
    }
}
#endif
