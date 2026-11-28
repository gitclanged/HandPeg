using System.IO;
using HandPegApp.Services;

namespace HandPegApp.Compositor.AiBridge;

// ----- Where AI runs, how much it may use, when it respawns, and which models it loads (Pass 6.0B Wave 0 spine) -----
//
// User decisions (Pass 6.0B): ONNX Runtime ships DirectML (x64 and ARM64) and Qualcomm QNN (ARM64) only, no CUDA; runtime and models are
// optional downloads on first use, pinned by SHA-256 like every other dependency (DependencyUpdater); Law 2's < 200 MB counts the editor
// only; Smart Lasso picks its model by device tier. Section 8: Auto never picks a secondary GPU (vision Auto is the compositor's adapter,
// which also hosts the zero-copy rings).

/// <summary>The ONNX Runtime execution providers HandPeg.AiWorker.exe loads (user decision: DirectML and QNN only; the processor last).</summary>
internal enum AiExecutionProvider
{
    None = 0,
    DirectML = 1,

    /// <summary>Qualcomm QNN (Hexagon NPU), ARM64 only.</summary>
    Qnn = 2,

    Cpu = 3,
}

/// <summary>Vision models take frames (zero-copy on the compositor's adapter); audio models take PCM (the NPU's natural work).</summary>
internal enum AiWorkload
{
    Vision = 0,
    Audio = 1,
}

internal enum AiDeviceKind
{
    Gpu = 0,
    Npu = 1,
    Processor = 2,
}

/// <summary>What placement needs to know about the machine: the compositor's resolved DXGI index and LUID, and the NPU DXCore found.</summary>
internal readonly record struct AiHardware(int CompositorAdapter, long CompositorLuid, long NpuLuid, bool NpuIsQualcomm, bool Arm64)
{
    public bool HasNpu => NpuLuid != 0;
}

/// <summary>
/// Where a workload runs: provider, device, DXGI index (-1 NPU or processor), LUID (0 when the launcher resolves it from the index) and
/// whether frames reach it without a copy (the compositor's own adapter).
/// </summary>
internal readonly record struct AiPlacement(AiExecutionProvider Provider, AiDeviceKind Device, int AdapterIndex, long Luid, bool ZeroCopy, string Why);

internal static class AiPlacements
{
    /// <summary>
    /// Resolves AppSettings.AiAdapter for a workload. Processor (-2): the CPU provider. NPU (-3): the NPU (QNN on a Snapdragon, else
    /// DirectML), or Auto without one. A DXGI index: DirectML there (zero-copy only when it is the compositor's). Auto (-1, and unknown
    /// values): audio on the NPU when there is one, everything else on the compositor's adapter, never an automatic secondary GPU.
    /// </summary>
    public static AiPlacement Resolve(AiWorkload workload, int setting, AiHardware hardware)
    {
        if (setting == HardwareRoles.ProcessorOnly)
            return new(AiExecutionProvider.Cpu, AiDeviceKind.Processor, -1, 0, false, "Processor, as chosen.");
        if (setting == AppSettings.AiAdapterNpu)
            return hardware.HasNpu ? Npu(hardware, "NPU, as chosen.") : Auto(workload, hardware, " (no NPU found)");
        if (setting >= 0)
        {
            var own = setting == hardware.CompositorAdapter;
            return new(AiExecutionProvider.DirectML, AiDeviceKind.Gpu, setting, own ? hardware.CompositorLuid : 0, own,
                own ? "The Compositor GPU, as chosen." : "Graphics card " + setting + ", as chosen (frames through system memory).");
        }

        return Auto(workload, hardware, "");
    }

    private static AiPlacement Auto(AiWorkload workload, AiHardware hardware, string note) =>
        workload == AiWorkload.Audio && hardware.HasNpu
            ? Npu(hardware, "NPU (Auto)" + note + ".")
            : new(AiExecutionProvider.DirectML, AiDeviceKind.Gpu, hardware.CompositorAdapter, hardware.CompositorLuid, true, "The Compositor GPU (Auto)" + note + ".");

    private static AiPlacement Npu(AiHardware hardware, string why) =>
        new(hardware.NpuIsQualcomm && hardware.Arm64 ? AiExecutionProvider.Qnn : AiExecutionProvider.DirectML, AiDeviceKind.Npu, -1, hardware.NpuLuid, false, why);

    /// <summary>The providers the runtime download carries for a RID (user decision: DirectML + QNN only).</summary>
    public static IReadOnlyList<AiExecutionProvider> Shipped(bool arm64) =>
        arm64 ? [AiExecutionProvider.DirectML, AiExecutionProvider.Qnn, AiExecutionProvider.Cpu] : [AiExecutionProvider.DirectML, AiExecutionProvider.Cpu];
}

/// <summary>When the worker may start and how much memory it may commit.</summary>
internal static class AiWorkerPolicy
{
    private const long Megabyte = 1L << 20, Gigabyte = 1L << 30;

    /// <summary>The smallest cap a setting gives, and Auto's range (a quarter of physical memory).</summary>
    public const long MinimumCap = 512 * Megabyte, AutoMinimum = 1 * Gigabyte, AutoMaximum = 8 * Gigabyte;

    /// <summary>Physical memory assumed when it is not known.</summary>
    public const long UnknownPhysical = 8 * Gigabyte;

    /// <summary>
    /// The worker's job-object cap (ProcessMemoryLimit) for AppSettings.AiWorkerMemoryCapMb: 0 (or less) Auto, a quarter of
    /// <paramref name="physicalBytes"/> within <see cref="AutoMinimum"/>..<see cref="AutoMaximum"/>; N MB at least <see cref="MinimumCap"/> and
    /// at most half of physical memory.
    /// </summary>
    public static long MemoryCapBytes(int settingMb, long physicalBytes)
    {
        var physical = physicalBytes > 0 ? physicalBytes : UnknownPhysical;
        return settingMb <= 0
            ? Math.Clamp(physical / 4, AutoMinimum, AutoMaximum)
            : Math.Clamp(settingMb * Megabyte, MinimumCap, Math.Max(MinimumCap, physical / 2));
    }

    /// <summary>The worker starts only with AI on, after Frame 1, and outside Fallback (Off and Fallback stay put until settings change).</summary>
    public static bool MayStart(bool enabled, bool frameOneShown, AiWorkerState state) =>
        enabled && frameOneShown && state is AiWorkerState.Idle or AiWorkerState.Lost;
}

/// <summary>Respawn after a crash: at once, then with a back-off, and never again after <see cref="MaxCrashes"/> in <see cref="WindowMilliseconds"/>.</summary>
internal static class AiWorkerRespawn
{
    public const int MaxCrashes = 3;

    public const long WindowMilliseconds = 60_000, BackOffMilliseconds = 1000;

    /// <summary>
    /// The delay before the next start given the crash times (Environment.TickCount64, the latest included): 0 after one crash in the
    /// window, <see cref="BackOffMilliseconds"/> after two, null (Fallback) at <see cref="MaxCrashes"/>. Crashes older than the window are forgotten.
    /// </summary>
    public static long? DelayMilliseconds(ReadOnlySpan<long> crashTimes, long now)
    {
        var recent = 0;
        foreach (var at in crashTimes)
        {
            if (at <= now && now - at < WindowMilliseconds)
                recent++;
        }

        return recent >= MaxCrashes ? null : recent == 2 ? BackOffMilliseconds : 0;
    }
}

// ----- Models -----

/// <summary>The models the worker loads (bit positions in AiControlHeader.LoadedModels).</summary>
internal enum AiModelId
{
    None = 0,
    EdgeSam = 1,
    Sam2 = 2,
    Rife = 3,
    DeepFilterNet3 = 4,
    Whisper = 5,
}

internal enum AiModelUse
{
    Segmentation = 0,
    FrameGeneration = 1,
    VoiceCleanup = 2,
    Transcription = 3,
}

/// <summary>A downloadable file: its local name, source (https), pinned SHA-256 and size; Url, Sha256 and Bytes stay empty until pinned.</summary>
internal sealed record AiModelFile(string Name, string? Url = null, string? Sha256 = null, long Bytes = 0)
{
    /// <summary>True when the file can be downloaded and verified: an https source, a 64-hex-digit SHA-256 and a size.</summary>
    public bool Pinned => Url is { } url && url.StartsWith("https://", StringComparison.Ordinal) && Bytes > 0 && Sha256 is { Length: 64 } sha && sha.All(Uri.IsHexDigit);
}

/// <summary>A model: its id, label, use, workload and files (all in <see cref="AiModels.Folder"/>).</summary>
internal sealed record AiModelSpec(AiModelId Id, string Label, AiModelUse Use, AiWorkload Workload, IReadOnlyList<AiModelFile> Files);

/// <summary>The model catalog, the runtime's files per RID, and the Smart Lasso's model pick.</summary>
internal static class AiModels
{
    /// <summary>Every model, in id order. Local names keep Studio Voice's VoiceModels.ModelPattern (DeepFilterNet3*.onnx).</summary>
    public static IReadOnlyList<AiModelSpec> All { get; } =
    [
        new(AiModelId.EdgeSam, "EdgeSAM", AiModelUse.Segmentation, AiWorkload.Vision, [new("EdgeSAM-encoder.onnx"), new("EdgeSAM-decoder.onnx")]),
        new(AiModelId.Sam2, "SAM 2", AiModelUse.Segmentation, AiWorkload.Vision, [new("SAM2-encoder.onnx"), new("SAM2-decoder.onnx")]),
        new(AiModelId.Rife, "RIFE", AiModelUse.FrameGeneration, AiWorkload.Vision, [new("RIFE.onnx")]),
        new(AiModelId.DeepFilterNet3, "DeepFilterNet3", AiModelUse.VoiceCleanup, AiWorkload.Audio,
            [new("DeepFilterNet3-enc.onnx"), new("DeepFilterNet3-erb_dec.onnx"), new("DeepFilterNet3-df_dec.onnx")]),
        new(AiModelId.Whisper, "Whisper", AiModelUse.Transcription, AiWorkload.Audio, [new("Whisper-encoder.onnx"), new("Whisper-decoder.onnx")]),
    ];

    public static AiModelSpec Of(AiModelId id) => All.FirstOrDefault(m => m.Id == id) ?? throw new ArgumentOutOfRangeException(nameof(id), id, "No such model.");

    /// <summary>Where model files live (deps\models, beside the whisper.cpp models) and where the runtime lives (deps\onnxruntime).</summary>
    public static string Folder => Path.Combine(AppPaths.Deps, "models");

    public static string RuntimeFolder => Path.Combine(AppPaths.Deps, "onnxruntime");

    /// <summary>The runtime download's files for a RID: ONNX Runtime and DirectML everywhere, the QNN provider and Hexagon libraries on ARM64.</summary>
    public static IReadOnlyList<AiModelFile> RuntimeFiles(bool arm64) => arm64
        ? [new("onnxruntime.dll"), new("DirectML.dll"), new("onnxruntime_providers_shared.dll"), new("onnxruntime_providers_qnn.dll"), new("QnnHtp.dll"), new("QnnSystem.dll")]
        : [new("onnxruntime.dll"), new("DirectML.dll")];

    /// <summary>True when every file of the model is in <paramref name="folder"/> (default <see cref="Folder"/>) and not empty.</summary>
    public static bool Installed(AiModelId id, string? folder = null)
    {
        var root = folder ?? Folder;
        return Of(id).Files is { Count: > 0 } files && files.All(f => new FileInfo(Path.Combine(root, f.Name)) is { Exists: true, Length: > 0 });
    }

    /// <summary>
    /// The Smart Lasso's model for AppSettings.SmartLassoModel: "edgesam" or "sam2" as chosen; "auto" (and unknown values) by device tier,
    /// SAM-2 on a big discrete card (MemoryTier.IsBigCard) and EdgeSAM on an NPU, the processor, unified memory, a small card or WARP.
    /// </summary>
    public static AiModelId PickSegmentation(string? setting, AiPlacement placement, bool bigCard) => setting switch
    {
        AppSettings.SmartLassoEdgeSam => AiModelId.EdgeSam,
        AppSettings.SmartLassoSam2 => AiModelId.Sam2,
        _ => placement.Device == AiDeviceKind.Gpu && bigCard ? AiModelId.Sam2 : AiModelId.EdgeSam,
    };
}
