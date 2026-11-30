using System.Globalization;
using System.IO;
using HandPegApp.Services;

namespace HandPegApp.Compositor.AiBridge;

// ----- Where AI runs, how much it may use, when it respawns, and which models it loads (Pass 6.0B Wave 0 spine) -----
//
// User decisions (Pass 6.0B): ONNX Runtime ships DirectML (x64 and ARM64) and Qualcomm QNN (ARM64) only, no CUDA; runtime and models are
// optional downloads on first use, pinned by SHA-256 like every other dependency (DependencyUpdater); Law 2's < 200 MB counts the editor
// only; Smart Lasso picks its model by device tier. Section 8: Auto never picks a secondary GPU (vision Auto is the compositor's adapter,
// which also hosts the zero-copy rings). Pass 6.0C adds the optional on-demand NVIDIA CUDA pack (CudaPackManager, pinned official
// NVIDIA / ONNX Runtime URLs or a local drop-in): placements stay DirectML, and the worker's session factory (OrtSession.Create) runs a
// DirectML session off the shared ring on CUDA when the pack serves the placement's own card (TriesCuda), else DirectML as before.

/// <summary>
/// The ONNX Runtime execution providers the runtime download carries (user decision: DirectML and QNN only; the processor last). The
/// optional CUDA pack's sessions report the unnamed value <see cref="AiPlacements.CudaProvider"/> (4), outside this shipped set.
/// </summary>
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

    /// <summary>Pass 6.0B2: every listed card's DXGI index and LUID, so a chosen card keeps its LUID (null: unknown, the launcher resolves it).</summary>
    public IReadOnlyList<(int Index, long Luid)>? Cards { get; init; }

    /// <summary>The LUID of DXGI index <paramref name="index"/>; 0 when unknown.</summary>
    public long LuidOf(int index)
    {
        foreach (var (at, luid) in Cards ?? [])
        {
            if (at == index)
                return luid;
        }

        return 0;
    }
}

/// <summary>
/// Where a workload runs: provider, device, DXGI index (-1 NPU or processor), LUID (0 when the launcher resolves it from the index) and
/// whether frames reach it without a copy (the compositor's own adapter).
/// </summary>
internal readonly partial record struct AiPlacement(AiExecutionProvider Provider, AiDeviceKind Device, int AdapterIndex, long Luid, bool ZeroCopy, string Why);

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
            // Pass 6.0B2: a card other than the compositor's keeps its own LUID (pinned, as the compositor's is), when listed.
            var own = setting == hardware.CompositorAdapter;
            return new(AiExecutionProvider.DirectML, AiDeviceKind.Gpu, setting, own ? hardware.CompositorLuid : hardware.LuidOf(setting), own,
                own ? "The Compositor GPU, as chosen." : "Graphics card " + setting + ", as chosen (frames through system memory).");
        }

        return Auto(workload, hardware, "");
    }

    /// <summary>
    /// Pass 6.0B2 (c): an Auto GPU placement routed across the N-GPU pool by live load when Multi-GPU AI is on (<paramref name="aiOffloadOn"/>):
    /// <see cref="AiRouting.Route"/> over the Primary GPU and every other card (QueryVideoMemoryInfo headroom beside active decode / QSV,
    /// activity, speed). The Resolve placement when routing keeps it home, when the setting is an explicit choice (a card, the NPU, the
    /// processor) or the workload runs on the NPU; a DirectML placement on the routed card (frames through system memory) otherwise; null
    /// when no GPU fits the model (the caller defers or keeps the native path).
    /// </summary>
    public static AiPlacement? Route(AiWorkload workload, AiRouteClass kind, long modelBytes, int setting, AiHardware hardware, in AiAdapterLoad primary,
        ReadOnlySpan<AiAdapterLoad> others, bool aiOffloadOn, bool integratedAllowed)
    {
        var resolved = Resolve(workload, setting, hardware);
        if (!aiOffloadOn || setting != HardwareRoles.Auto || resolved.Device != AiDeviceKind.Gpu)
            return resolved;
        var route = AiRouting.Route(kind, modelBytes, primary, others, aiOffloadOn, integratedAllowed);
        if (route.Tier == GpuTier.None)
            return null;
        if (route.Tier == GpuTier.Primary)
            return resolved with { Why = resolved.Why.TrimEnd('.') + ": " + route.Why + "." };
        return new(AiExecutionProvider.DirectML, AiDeviceKind.Gpu, route.AdapterIndex, route.Luid, false, route.Why + " (Multi-GPU, frames through system memory).");
    }

    private static AiPlacement Auto(AiWorkload workload, AiHardware hardware, string note) =>
        workload == AiWorkload.Audio && hardware.HasNpu
            ? Npu(hardware, "NPU (Auto)" + note + ".")
            : new(AiExecutionProvider.DirectML, AiDeviceKind.Gpu, hardware.CompositorAdapter, hardware.CompositorLuid, true, "The Compositor GPU (Auto)" + note + ".");

    private static AiPlacement Npu(AiHardware hardware, string why) =>
        new(hardware.NpuIsQualcomm && hardware.Arm64 ? AiExecutionProvider.Qnn : AiExecutionProvider.DirectML, AiDeviceKind.Npu, -1, hardware.NpuLuid, false, why);

    /// <summary>The providers the runtime download carries for a RID (user decision: DirectML + QNN only; CUDA is the optional pack).</summary>
    public static IReadOnlyList<AiExecutionProvider> Shipped(bool arm64) =>
        arm64 ? [AiExecutionProvider.DirectML, AiExecutionProvider.Qnn, AiExecutionProvider.Cpu] : [AiExecutionProvider.DirectML, AiExecutionProvider.Cpu];

    /// <summary>
    /// Pass 6.0C: the provider value a session on the optional NVIDIA CUDA pack reports (control header, OrtSession.Provider). Unnamed
    /// in <see cref="AiExecutionProvider"/>, which lists what the runtime download ships; never a placement's provider (handlers treat
    /// anything but DirectML as the processor): the worker upgrades a DirectML session to it (<see cref="TriesCuda"/>).
    /// </summary>
    public const AiExecutionProvider CudaProvider = (AiExecutionProvider)4;

    /// <summary>Environment switch read by the worker: "0", "off" or "false" keeps every session off the optional CUDA pack.</summary>
    public const string CudaVariable = "HANDPEG_AI_CUDA";

    /// <summary>Whether <paramref name="provider"/> is one a session can report: a shipped provider or the CUDA pack's.</summary>
    public static bool IsKnown(AiExecutionProvider provider) => provider == CudaProvider || Enum.IsDefined(provider);

    /// <summary>Whether <see cref="CudaVariable"/>'s value switches the optional CUDA pack off.</summary>
    public static bool CudaSwitchedOff(string? value) => value?.Trim() is { } text
        && (text == "0" || text.Equals("off", StringComparison.OrdinalIgnoreCase) || text.Equals("false", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Pass 6.0C: whether a session asked of <paramref name="asked"/> tries the optional CUDA pack first. Only a DirectML session off the
    /// shared ring (a ring session binds D3D12 buffers zero-copy and stays DirectML) whose placement card is CUDA device
    /// <paramref name="cudaOrdinal"/> (matched by LUID, so never another card, Section 8; -1 when the pack cannot serve it). The NPU, the
    /// processor and QNN never change.
    /// </summary>
    public static bool TriesCuda(AiExecutionProvider asked, bool onRing, int cudaOrdinal) =>
        asked == AiExecutionProvider.DirectML && !onRing && cudaOrdinal >= 0;

    /// <summary>The AI backend's label for job progress and logs ("CUDA", "DirectML", "QNN", "CPU"; empty for none).</summary>
    public static string Label(AiExecutionProvider provider) => provider switch
    {
        CudaProvider => "CUDA",
        AiExecutionProvider.DirectML => "DirectML",
        AiExecutionProvider.Qnn => "QNN",
        AiExecutionProvider.Cpu => "CPU",
        _ => "",
    };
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

    /// <summary>Pass 6.0.4: MobileCLIP-S0's image encoder (quantized) for the VOD chapterizer. 6 is HTDemucs's (AudioStemModels.ModelId).</summary>
    MobileClip = 7,
}

internal enum AiModelUse
{
    Segmentation = 0,
    FrameGeneration = 1,
    VoiceCleanup = 2,
    Transcription = 3,

    /// <summary>Scene embeddings for VOD game and match chapters (Pass 6.0.4).</summary>
    SceneEmbedding = 4,
}

/// <summary>
/// A downloadable file: its local name, source (https), pinned SHA-256 and size of the file as installed, and, when the source is an
/// archive (a NuGet package's zip, a .tar.gz), the entry it is taken from (AiDownloads verifies the extracted bytes, not the archive).
/// </summary>
internal sealed record AiModelFile(string Name, string? Url = null, string? Sha256 = null, long Bytes = 0, string? Entry = null)
{
    /// <summary>True when the file can be downloaded and verified: an https source, a 64-hex-digit SHA-256 and a size.</summary>
    public bool Pinned => Url is { } url && url.StartsWith("https://", StringComparison.Ordinal) && Bytes > 0 && Sha256 is { Length: 64 } sha && sha.All(Uri.IsHexDigit);
}

/// <summary>
/// The pinned sources (user decision: pinned by SHA-256 like DependencyUpdater.PinnedBuilds and ModelSha256). Digests are the files' own
/// (Hugging Face LFS SHA-256 at a fixed revision; NuGet package entries hashed from the immutable packages, 2026-11-27). Updated per release.
/// </summary>
internal static class AiPins
{
    /// <summary>ONNX Runtime 1.24.4 (DirectML build, x64 and ARM64; QNN provider and Qualcomm libraries, ARM64) and DirectML 1.15.4.</summary>
    public const string OrtDirectMl = "https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime.directml/1.24.4/microsoft.ml.onnxruntime.directml.1.24.4.nupkg",
        OrtQnn = "https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime.qnn/1.24.4/microsoft.ml.onnxruntime.qnn.1.24.4.nupkg",
        DirectMl = "https://api.nuget.org/v3-flatcontainer/microsoft.ai.directml/1.15.4/microsoft.ai.directml.1.15.4.nupkg";

    public const string EdgeSam = "https://huggingface.co/chongzhou/EdgeSAM/resolve/e0564124628944e1622973d4e0f68158b46f035a/",
        Sam2 = "https://huggingface.co/vietanhdev/segment-anything-2-onnx-models/resolve/071f58077599431edd0e5d2ac52ecca4c78f1cab/",
        Rife = "https://huggingface.co/square-zero-labs/rife-onnx/resolve/3e37ca8a1cece12c13111d66533f11d569d231a7/",
        DeepFilterNet3 = "https://raw.githubusercontent.com/Rikorose/DeepFilterNet/84d57ec2c08fe08e68a13fb32a58cd7092060a0f/models/DeepFilterNet3_onnx.tar.gz",
        Whisper = "https://huggingface.co/onnx-community/whisper-base/resolve/27a07b4b52b3a4c5886134bb4320e93e1a4bbc7c/onnx/",
        MobileClip = "https://huggingface.co/Xenova/mobileclip_s0/resolve/757d59c9c6870a76a4b0306f05f5061bca15c39f/onnx/";

    private const string X64 = "runtimes/win-x64/native/", Arm64 = "runtimes/win-arm64/native/";

    public static readonly AiModelFile[] RuntimeX64 =
    [
        new("onnxruntime.dll", OrtDirectMl, "e7eedec6a6f26dc39dc948276a75ef6d2bee3fff944d874ceed0bbd3b97bff40", 17328152, X64 + "onnxruntime.dll"),
        new("DirectML.dll", DirectMl, "9c9e6d822561c6c41b90e6994b3e8857cf1d66dbfb1e0c4c799c7c89b4e92da1", 18527776, "bin/x64-win/DirectML.dll"),
    ];

    // The DirectML build's core (it loads the shared QNN provider by name) with its own provider bridge; QNN's provider and the Hexagon
    // libraries (V73: Snapdragon X; V81: X2) from the QNN package of the same version; QnnHtpPrepare.dll prepares graphs on the device.
    public static readonly AiModelFile[] RuntimeArm64 =
    [
        new("onnxruntime.dll", OrtDirectMl, "939fa0be435d253eadd9e394ee94ad6b6ac1878c83b64118bb4bda669eb0e28c", 17546784, Arm64 + "onnxruntime.dll"),
        new("DirectML.dll", DirectMl, "77b0db83ff903f2323f5caf538499d75af6038bbea23b7959f7d232d9a4ab9d4", 18444832, "bin/arm64-win/DirectML.dll"),
        new("onnxruntime_providers_shared.dll", OrtDirectMl, "3923290b6fc5dcd754b4d533463a9b8b46da0889d3991ef4f9b9afa17929e3e2", 21528, Arm64 + "onnxruntime_providers_shared.dll"),
        new("onnxruntime_providers_qnn.dll", OrtQnn, "43029629bb3b35fe98d92fa32e8fcd9960510f3a64ff11e706101b57590734f0", 5099592, Arm64 + "onnxruntime_providers_qnn.dll"),
        new("QnnHtp.dll", OrtQnn, "ba47c8b3830991099f4977a9bc0acb45df82a218306b9240ea5d4060f7d9262d", 4564672, Arm64 + "QnnHtp.dll"),
        new("QnnSystem.dll", OrtQnn, "6b5fab5dd874e6ec16978894161c4d40a32bdc9b876f6743d6ac09b098474976", 4522176, Arm64 + "QnnSystem.dll"),
        new("QnnHtpPrepare.dll", OrtQnn, "54e4d0a48538c1701e458a4320fa4423634ad8fdd695f522d4f52f29061283bc", 176059072, Arm64 + "QnnHtpPrepare.dll"),
        new("QnnHtpV73Stub.dll", OrtQnn, "778828b7331a4eb7b120dbdff263a5bf03fc7691d9b6e9afd7efbfa3935cdb98", 1021120, Arm64 + "QnnHtpV73Stub.dll"),
        new("libQnnHtpV73Skel.so", OrtQnn, "b1f0c26b1722a220742802f57647ed70ce89f574f115e5789baa27a81b9def7a", 10249464, Arm64 + "libQnnHtpV73Skel.so"),
        new("QnnHtpV81Stub.dll", OrtQnn, "ab9994db8317cac4d0063d655b0220366fcb156e8facc7fc21a0a0b5da86812c", 1021120, Arm64 + "QnnHtpV81Stub.dll"),
        new("libQnnHtpV81Skel.so", OrtQnn, "a3e62af7044227804bc229437107cb54425e05f43d57cc26a876dd94d54a0cfc", 11271968, Arm64 + "libQnnHtpV81Skel.so"),
    ];
}

/// <summary>A model: its id, label, use, workload and files (all in <see cref="AiModels.Folder"/>).</summary>
internal sealed record AiModelSpec(AiModelId Id, string Label, AiModelUse Use, AiWorkload Workload, IReadOnlyList<AiModelFile> Files);

/// <summary>The model catalog, the runtime's files per RID, and the Smart Lasso's model pick.</summary>
internal static class AiModels
{
    /// <summary>Every model, in id order. Local names keep Studio Voice's VoiceModels.ModelPattern (DeepFilterNet3*.onnx).</summary>
    public static IReadOnlyList<AiModelSpec> All { get; } =
    [
        new(AiModelId.EdgeSam, "EdgeSAM", AiModelUse.Segmentation, AiWorkload.Vision,
        [
            new("EdgeSAM-encoder.onnx", AiPins.EdgeSam + "edge_sam_3x_encoder.onnx", "719a498cf5b3fe9be9f01ee513e13d3915f9028aa4f23dfd30eaaa0a17143159", 22098300),
            new("EdgeSAM-decoder.onnx", AiPins.EdgeSam + "edge_sam_3x_decoder.onnx", "83a2174d54571596913dcb7455d021e713623c3dca30a31c8c41ab98c9fb0863", 15937006),
        ]),
        new(AiModelId.Sam2, "SAM 2", AiModelUse.Segmentation, AiWorkload.Vision,
        [
            new("SAM2-encoder.onnx", AiPins.Sam2 + "sam2_hiera_small.encoder.onnx", "f6a7c74dee5b2e71cce3f0475b778f0f28fa3e6c3646c79027302123d2197f40", 162703493),
            new("SAM2-decoder.onnx", AiPins.Sam2 + "sam2_hiera_small.decoder.onnx", "e07f799d2afe8640ef21f47096ad154d9289bb53041191499ebbea8933ef047b", 20640886),
        ]),
        new(AiModelId.Rife, "RIFE", AiModelUse.FrameGeneration, AiWorkload.Vision,
            [new("RIFE.onnx", AiPins.Rife + "rife422lite_fp16.onnx", "db2448dcad2d99f538691dccd1b95ddbd7a12c9ef87e94bfaabf1c73083b16f5", 9834707)]),
        new(AiModelId.DeepFilterNet3, "DeepFilterNet3", AiModelUse.VoiceCleanup, AiWorkload.Audio,
        [
            new("DeepFilterNet3-enc.onnx", AiPins.DeepFilterNet3, "7c5399d3da8a50ebef1c1a0ae421b33376aa5e45d0e92df16da7e83c9c131916", 1954042, "tmp/export/enc.onnx"),
            new("DeepFilterNet3-erb_dec.onnx", AiPins.DeepFilterNet3, "ab669a1d10afe20911728b33053a452071042317a90581092b325da7b2f9d895", 3292397, "tmp/export/erb_dec.onnx"),
            new("DeepFilterNet3-df_dec.onnx", AiPins.DeepFilterNet3, "23114ce3b0f6464b763ee62f7bb8aab6b2a129a21eabd5bcfe59413db05f278a", 3340803, "tmp/export/df_dec.onnx"),
        ]),
        new(AiModelId.Whisper, "Whisper", AiModelUse.Transcription, AiWorkload.Audio,
        [
            new("Whisper-encoder.onnx", AiPins.Whisper + "encoder_model.onnx", "a9f3b752833b49e880dec91ee5b6d936112be7c3ea07c221024ba493439f46fe", 82468078),
            new("Whisper-decoder.onnx", AiPins.Whisper + "decoder_model.onnx", "70d26763610c0d6bb407373b7f30d415252ee470e62a0f816c8a46b2caca7326", 208289724),
        ]),

        // Pass 6.0.4: the VOD chapterizer's scene embeddings (2026-11-29 pin; uint8 dynamic quantization, 256 x 256 RGB in, 512 out).
        new(AiModelId.MobileClip, "MobileCLIP-S0", AiModelUse.SceneEmbedding, AiWorkload.Vision,
            [new("MobileCLIP-S0-vision.onnx", AiPins.MobileClip + "vision_model_quantized.onnx", "fcbd153d1aa1314fb72ea39b20c37e0572e7e7b05359b51f3efee5d682658472", 11846843)]),
    ];

    public static AiModelSpec Of(AiModelId id) => All.FirstOrDefault(m => m.Id == id) ?? throw new ArgumentOutOfRangeException(nameof(id), id, "No such model.");

    /// <summary>Where model files live (deps\models, beside the whisper.cpp models) and where the runtime lives (deps\onnxruntime).</summary>
    public static string Folder => Path.Combine(AppPaths.Deps, "models");

    public static string RuntimeFolder => Path.Combine(AppPaths.Deps, "onnxruntime");

    /// <summary>The runtime download's files for a RID: ONNX Runtime and DirectML everywhere, the QNN provider and Hexagon libraries on ARM64.</summary>
    public static IReadOnlyList<AiModelFile> RuntimeFiles(bool arm64) => arm64 ? AiPins.RuntimeArm64 : AiPins.RuntimeX64;

    /// <summary>
    /// True when every file of the model is in <paramref name="folder"/> (default <see cref="Folder"/>) and not empty. A file the user put
    /// there (an export of their own) counts: it is used as it is, never overwritten and never downloaded over (AiDownloads).
    /// </summary>
    public static bool Installed(AiModelId id, string? folder = null)
    {
        var root = folder ?? Folder;
        return Of(id).Files is { Count: > 0 } files && files.All(f => Present(root, f));
    }

    /// <summary>True when <paramref name="file"/> is in <paramref name="folder"/> and not empty (downloaded, or dropped in by the user).</summary>
    public static bool Present(string folder, AiModelFile file) => new FileInfo(Path.Combine(folder, file.Name)) is { Exists: true, Length: > 0 };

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
/// <summary>Detected multi-GPU topology (distinct physical GPUs, excluding duplicate display listings).</summary>
public enum MultiGpuTopology
{
    None,
    SingleGpu,
    DualGpuDiscretePlusIntegrated,
    DualGpuDiscretePlusDiscrete,
    TripleGpuMixed,
}

/// <summary>High-level hardware tier derived from detected GPUs and D3D12 capability flags.</summary>
public enum HardwareTierClass
{
    Unknown,
    SoftwareFallback,
    MobileUnified,
    Mainstream,
    Enthusiast,
    Workstation,
}

/// <summary>
/// Pure-C# AI &amp; multi-GPU workload placement plan. Honors primary-GPU defaults (CLAUDE.md 8): secondary discrete GPUs and
/// integrated GPUs never receive background or AI overflow work unless explicitly opted in.
/// </summary>
public sealed record AiPlacementPlan(
    MultiGpuTopology Topology,
    HardwareTierClass Tier,
    int DistinctGpuCount,
    int PrimaryGpuIndex,
    string PrimaryGpuName,
    int? SecondaryDiscreteIndex,
    string? SecondaryDiscreteName,
    int? IntegratedGpuIndex,
    string? IntegratedGpuName,
    int? AiOverflowGpuIndex,
    string? AiOverflowGpuName,
    string ExecutionProvider,
    bool MultiGpuOverflowEnabled,
    bool IgpuOverflowEnabled,
    bool HasNvidiaCuda,
    bool HasNpu,
    string TopologyLabel,
    string Summary,
    string OverflowStatus)
{
    public bool CanMultiGpuOverflow => SecondaryDiscreteIndex is not null;

    public bool CanIgpuOverflow => IntegratedGpuIndex is not null && PrimaryGpuIndex != IntegratedGpuIndex;
}

/// <summary>
/// Automatic single/dual/triple-GPU topology detection, hardware tier classification, and opt-in Multi-GPU / iGPU overflow placement
/// for local AI models (whisper.cpp, EdgeSAM/SAM-2, RIFE, DeepFilterNet3). Runs pure in-memory over <see cref="HardwareBenchmarkResult"/>
/// with zero D3D/DXGI calls on the UI thread.
/// </summary>
internal readonly partial record struct AiPlacement
{
    private const uint VendorNvidia = 0x10DE;
    private const long DiscreteVramFloorMb = 1024;
    private const long EnthusiastVramMb = 12288;
    private const long WorkstationVramMb = 20480;

    /// <summary>True when a benchmark adapter represents a discrete GPU (dedicated VRAM &gt;= 1 GB and non-unified).</summary>
    public static bool IsDiscrete(HardwareBenchmarkAdapter adapter) =>
        !adapter.UnifiedMemory && adapter.DedicatedVideoMemoryMb >= DiscreteVramFloorMb;

    /// <summary>True when a benchmark adapter represents an integrated / unified-memory GPU.</summary>
    public static bool IsIntegrated(HardwareBenchmarkAdapter adapter) => !IsDiscrete(adapter);

    /// <summary>Classifies the physical GPU topology from distinct (non-twin) adapters.</summary>
    public static MultiGpuTopology DetectTopology(IReadOnlyList<HardwareBenchmarkAdapter> distinctAdapters)
    {
        if (distinctAdapters.Count == 0)
            return MultiGpuTopology.None;
        if (distinctAdapters.Count == 1)
            return MultiGpuTopology.SingleGpu;
        if (distinctAdapters.Count >= 3)
            return MultiGpuTopology.TripleGpuMixed;

        var discreteCount = distinctAdapters.Count(IsDiscrete);
        return discreteCount >= 2
            ? MultiGpuTopology.DualGpuDiscretePlusDiscrete
            : MultiGpuTopology.DualGpuDiscretePlusIntegrated;
    }

    /// <summary>Human-readable badge label for a topology (&lt;= 4 words).</summary>
    public static string TopologyLabelOf(MultiGpuTopology topology) => topology switch
    {
        MultiGpuTopology.SingleGpu => "Single GPU",
        MultiGpuTopology.DualGpuDiscretePlusIntegrated => "Dual GPU (dGPU + iGPU)",
        MultiGpuTopology.DualGpuDiscretePlusDiscrete => "Dual Discrete GPU",
        MultiGpuTopology.TripleGpuMixed => "Triple GPU Setup",
        _ => "Detecting GPUs",
    };

    /// <summary>Classifies overall workstation/enthusiast/mainstream/mobile tier from primary GPU and optional D3D12 flags.</summary>
    public static HardwareTierClass ClassifyTier(HardwareBenchmarkAdapter? primary, int discreteCount, GpuCapabilityFlags dx12Flags = GpuCapabilityFlags.None)
    {
        if ((dx12Flags & GpuCapabilityFlags.Warp) != 0)
            return HardwareTierClass.SoftwareFallback;
        if (primary is null)
            return HardwareTierClass.Unknown;
        if (IsIntegrated(primary))
            return HardwareTierClass.MobileUnified;
        if (primary.DedicatedVideoMemoryMb >= WorkstationVramMb || (discreteCount >= 2 && primary.DedicatedVideoMemoryMb >= EnthusiastVramMb))
            return HardwareTierClass.Workstation;
        if (primary.DedicatedVideoMemoryMb >= EnthusiastVramMb || (dx12Flags & GpuCapabilityFlags.RayQuery) != 0)
            return HardwareTierClass.Enthusiast;
        return HardwareTierClass.Mainstream;
    }

    /// <summary>
    /// Computes the AI &amp; multi-GPU placement plan for <paramref name="profile"/> under the user's opt-in overflow toggles.
    /// Primary GPU handles all work by default; secondary discrete or iGPU overflow activates only when opted in and present.
    /// </summary>
    public static AiPlacementPlan Plan(
        HardwareBenchmarkResult? profile,
        bool enableMultiGpuOverflow,
        bool enableIgpuOverflow,
        GpuCapabilityFlags dx12Flags = GpuCapabilityFlags.None)
    {
        var distinct = profile?.Adapters.Where(a => a.SameCardAs < 0).ToList() ?? [];
        var topology = DetectTopology(distinct);
        var hasNpu = (profile?.Npus.Count ?? 0) > 0;
        var hasNvidia = distinct.Any(a => a.VendorId == VendorNvidia);

        var primary = PickPrimary(profile, distinct);
        var secondaryDiscrete = distinct
            .Where(a => primary is null || a.Index != primary.Index)
            .Where(IsDiscrete)
            .OrderByDescending(a => a.DedicatedVideoMemoryMb)
            .ThenBy(a => a.Index)
            .FirstOrDefault();
        var integrated = distinct
            .Where(a => primary is null || a.Index != primary.Index)
            .Where(IsIntegrated)
            .OrderByDescending(a => a.DedicatedVideoMemoryMb)
            .ThenBy(a => a.Index)
            .FirstOrDefault();

        var tier = ClassifyTier(primary, distinct.Count(IsDiscrete), dx12Flags);

        // Overflow routing: strict opt-in only (secondary discrete takes priority over iGPU when both are enabled).
        HardwareBenchmarkAdapter? overflow = null;
        if (enableMultiGpuOverflow && secondaryDiscrete is not null)
            overflow = secondaryDiscrete;
        else if (enableIgpuOverflow && integrated is not null)
            overflow = integrated;

        var provider = (dx12Flags & GpuCapabilityFlags.Warp) != 0 ? "CPU"
            : hasNvidia ? "CUDA / DirectML"
            : hasNpu && primary is not null && IsIntegrated(primary) ? "DirectML + NPU"
            : primary is not null ? "DirectML"
            : "CPU";

        var label = TopologyLabelOf(topology);
        var summary = topology switch
        {
            MultiGpuTopology.None => "Waiting for hardware scan",
            MultiGpuTopology.SingleGpu => string.Create(CultureInfo.InvariantCulture, $"{label} · {TierLabel(tier)} · {provider}"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{label} ({distinct.Count} GPUs) · {TierLabel(tier)}"),
        };

        var overflowStatus = overflow is not null
            ? $"AI overflow routed to {ShortGpuName(overflow.Name)}"
            : secondaryDiscrete is not null || integrated is not null
                ? "Primary GPU only (enable overflow below to offload AI)"
                : "Single GPU active (primary handles preview and AI)";

        return new AiPlacementPlan(
            Topology: topology,
            Tier: tier,
            DistinctGpuCount: distinct.Count,
            PrimaryGpuIndex: primary?.Index ?? HardwareRoles.Auto,
            PrimaryGpuName: primary?.Name ?? "Auto",
            SecondaryDiscreteIndex: secondaryDiscrete?.Index,
            SecondaryDiscreteName: secondaryDiscrete?.Name,
            IntegratedGpuIndex: integrated?.Index,
            IntegratedGpuName: integrated?.Name,
            AiOverflowGpuIndex: overflow?.Index,
            AiOverflowGpuName: overflow?.Name,
            ExecutionProvider: provider,
            MultiGpuOverflowEnabled: enableMultiGpuOverflow && secondaryDiscrete is not null,
            IgpuOverflowEnabled: enableIgpuOverflow && integrated is not null,
            HasNvidiaCuda: hasNvidia,
            HasNpu: hasNpu,
            TopologyLabel: label,
            Summary: summary,
            OverflowStatus: overflowStatus);
    }

    /// <summary>Returns the recommended optional AI pack IDs for Screen 1 based on the detected hardware.</summary>
    public static IReadOnlyList<string> RecommendOptionalPacks(HardwareBenchmarkResult? profile)
    {
        var packs = new List<string> { DependencyUpdater.PackWhisper };
        var distinct = profile?.Adapters.Where(a => a.SameCardAs < 0).ToList() ?? [];
        var primary = PickPrimary(profile, distinct);
        if (primary is not null && IsDiscrete(primary))
        {
            packs.Add(DependencyUpdater.PackEdgeSam);
            packs.Add(DependencyUpdater.PackRife);
            packs.Add(DependencyUpdater.PackDeepFilterNet3);
        }
        else if (primary is not null)
        {
            packs.Add(DependencyUpdater.PackDeepFilterNet3);
        }

        if (distinct.Any(a => a.VendorId == VendorNvidia))
            packs.Add(DependencyUpdater.PackNvidiaCuda);
        return packs;
    }

    /// <summary>Display label for a hardware tier (&lt;= 2 words).</summary>
    public static string TierLabel(HardwareTierClass tier) => tier switch
    {
        HardwareTierClass.Workstation => "Workstation",
        HardwareTierClass.Enthusiast => "Enthusiast",
        HardwareTierClass.Mainstream => "Mainstream",
        HardwareTierClass.MobileUnified => "Unified",
        HardwareTierClass.SoftwareFallback => "Software",
        _ => "Auto",
    };

    private static HardwareBenchmarkAdapter? PickPrimary(HardwareBenchmarkResult? profile, List<HardwareBenchmarkAdapter> distinct)
    {
        if (distinct.Count == 0)
            return null;
        if (profile?.Recommended.Compositor is >= 0 and var rec && distinct.FirstOrDefault(a => a.Index == rec) is { } recommended)
            return recommended;
        return distinct
            .OrderByDescending(IsDiscrete)
            .ThenByDescending(a => a.DedicatedVideoMemoryMb)
            .ThenBy(a => a.Index)
            .First();
    }

    private static string ShortGpuName(string name)
    {
        var cleaned = name.Replace("(R)", "", StringComparison.Ordinal).Replace("(TM)", "", StringComparison.Ordinal).Trim();
        return cleaned.Length <= 28 ? cleaned : cleaned[..28].TrimEnd();
    }
}
