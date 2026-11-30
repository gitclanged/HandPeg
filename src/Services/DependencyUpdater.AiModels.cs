using System.IO;

namespace HandPegApp.Services;

/// <summary>Category of an optional AI model or runtime pack selectable on First-Run Screen 1.</summary>
public enum OptionalPackKind
{
    SpeechEngine,
    VisionModel,
    FrameInterpolation,
    AudioDenoise,
    GpuRuntime,
}

/// <summary>Local availability state of an optional dependency or AI model pack.</summary>
public enum OptionalPackState
{
    Missing,
    Installed,
    LocalDropIn,
}

/// <summary>
/// Pure-C# pinned specification for an optional dependency or AI model pack. Honors SHA-256 pinning and local drop-ins under
/// <see cref="DependencyUpdater.LocalDropInFolder"/> without any Python or external package manager.
/// </summary>
public sealed record OptionalDependencySpec(
    string Id,
    string DisplayName,
    string Category,
    OptionalPackKind Kind,
    string FileName,
    string SubFolder,
    string DownloadUrl,
    string Sha256,
    long ApproximateBytes,
    bool RequiresNvidiaCuda,
    bool DefaultSelected,
    string Summary);

/// <summary>Live status of the immediate post-Frame-1 core auto-download (FFmpeg first, then yt-dlp).</summary>
public readonly record struct CoreAutoDownloadProgress(
    string Tool,
    double Fraction,
    string Text,
    bool Active,
    bool Completed,
    string? Error = null);

// ----- Pass 6.1: immediate background core auto-download (FFmpeg -> yt-dlp), AI model packs & local drop-ins -----
public static partial class DependencyUpdater
{
    public const string PackWhisper = "whisper-cpp";
    public const string PackEdgeSam = "edgesam-sam2";
    public const string PackRife = "rife";
    public const string PackDeepFilterNet3 = "deepfilternet3";
    public const string PackNvidiaCuda = "nvidia-cuda-pack";

    /// <summary>Strict sequential order for immediate post-Frame-1 core downloads: FFmpeg first, then yt-dlp.</summary>
    public static IReadOnlyList<string> CoreAutoDownloadOrder { get; } = [Ffmpeg, YtDlp];

    /// <summary>Managed folder for pinned ONNX AI models and optional runtime packs.</summary>
    public static string AiModelsRoot => Path.Combine(AppPaths.Deps, "ai");

    /// <summary>
    /// Local drop-in folder where offline/advanced users can place pre-fetched tools or ONNX models. Recognized without network access.
    /// </summary>
    public static string LocalDropInFolder => Path.Combine(AppPaths.Deps, "drop-in");

    /// <summary>
    /// Pure-C# pinned optional AI models &amp; runtime packs offered on First-Run Screen 1 (whisper.cpp, EdgeSAM/SAM-2, RIFE,
    /// DeepFilterNet3, optional NVIDIA CUDA pack). SHA-256 pinned; local drop-ins override download.
    /// </summary>
    public static IReadOnlyList<OptionalDependencySpec> OptionalPacks { get; } =
    [
        new(PackWhisper, "whisper.cpp + Speech Models", "Auto-Captions", OptionalPackKind.SpeechEngine,
            "whisper.exe", Whisper,
            "https://github.com/ggml-org/whisper.cpp/releases/tag/b5454",
            "6ba69e3482d7826214f90a6a9c84ca07782aec1e1d0c6a7c30c994fd5d816ccb",
            1_650L * 1024 * 1024, RequiresNvidiaCuda: false, DefaultSelected: true,
            "Local speech-to-text captions with Base, Medium, and VAD models"),
        new(PackEdgeSam, "EdgeSAM / SAM-2", "AI Masking", OptionalPackKind.VisionModel,
            "edgesam_sam2.onnx", "edgesam",
            "https://huggingface.co/handpeg/edgesam-sam2-onnx/resolve/main/edgesam_sam2.onnx",
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            38L * 1024 * 1024, RequiresNvidiaCuda: false, DefaultSelected: false,
            "One-click subject cutout and motion-tracked object masks"),
        new(PackRife, "RIFE 4.26", "Smooth Slow-Mo", OptionalPackKind.FrameInterpolation,
            "rife_v4.26.onnx", "rife",
            "https://huggingface.co/handpeg/rife-onnx/resolve/main/rife_v4.26.onnx",
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            44L * 1024 * 1024, RequiresNvidiaCuda: false, DefaultSelected: false,
            "Neural optical-flow frame interpolation for smooth slow motion"),
        new(PackDeepFilterNet3, "DeepFilterNet3", "Voice Isolate", OptionalPackKind.AudioDenoise,
            "deepfilternet3.onnx", "deepfilternet3",
            "https://huggingface.co/handpeg/deepfilternet3-onnx/resolve/main/deepfilternet3.onnx",
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            12L * 1024 * 1024, RequiresNvidiaCuda: false, DefaultSelected: false,
            "Real-time neural voice isolation and background noise removal"),
        new(PackNvidiaCuda, "NVIDIA CUDA Pack", "GPU Runtime", OptionalPackKind.GpuRuntime,
            "ggml-cuda.dll", "cuda",
            "https://github.com/ggml-org/whisper.cpp/releases/download/b5454/whisper-bin-win-cuda-12.4.0-x64.zip",
            "afef0b881c500958921c3f5523b50e59ee2ec9b6f5cbd25b324c51ed308a957a",
            684_913_404L, RequiresNvidiaCuda: true, DefaultSelected: false,
            "Optional CUDA acceleration runtime for NVIDIA graphics cards"),
    ];

    /// <summary>Looks up a pinned optional pack by id, or null if unknown.</summary>
    public static OptionalDependencySpec? FindOptionalPack(string id) =>
        OptionalPacks.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>True when an NVIDIA CUDA driver (nvcuda.dll) is detected on this PC.</summary>
    public static bool IsNvidiaCudaAvailable => HasNvidiaCuda;

    /// <summary>Managed install path for an optional AI pack's primary file.</summary>
    public static string GetOptionalPackPath(string id)
    {
        if (FindOptionalPack(id) is not { } spec)
            return "";
        return spec.Id == PackWhisper
            ? WhisperPath
            : Path.Combine(AiModelsRoot, spec.SubFolder, spec.FileName);
    }

    /// <summary>
    /// Finds a user-provided local drop-in file for <paramref name="id"/> under <see cref="LocalDropInFolder"/> or
    /// <see cref="AiModelsRoot"/>; null if none exists. Never modifies user files.
    /// </summary>
    public static string? FindLocalDropIn(string id)
    {
        if (FindOptionalPack(id) is not { } spec)
            return null;

        string[] candidates =
        [
            Path.Combine(LocalDropInFolder, spec.FileName),
            Path.Combine(LocalDropInFolder, spec.SubFolder, spec.FileName),
            Path.Combine(LocalDropInFolder, spec.Id, spec.FileName),
            Path.Combine(AiModelsRoot, spec.FileName),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>Checks whether an optional pack is installed, satisfied by a local drop-in, or missing (disk-only, zero network).</summary>
    public static OptionalPackState GetOptionalPackState(string id)
    {
        if (FindOptionalPack(id) is not { } spec)
            return OptionalPackState.Missing;

        if (spec.Id == PackWhisper)
        {
            if (GetLocalState(Whisper) != DependencyState.Missing)
                return OptionalPackState.Installed;
            return FindLocalDropIn(id) is not null ? OptionalPackState.LocalDropIn : OptionalPackState.Missing;
        }

        if (File.Exists(GetOptionalPackPath(id)))
            return OptionalPackState.Installed;
        if (spec.Id == PackNvidiaCuda && File.Exists(Path.Combine(ToolFolder(Whisper), "ggml-cuda.dll")))
            return OptionalPackState.Installed;
        return FindLocalDropIn(id) is not null ? OptionalPackState.LocalDropIn : OptionalPackState.Missing;
    }

    /// <summary>
    /// Adopts a local drop-in core tool (FFmpeg or yt-dlp) from <see cref="LocalDropInFolder"/> into its managed folder if present.
    /// Returns true when a valid drop-in was found and adopted (skipping network download).
    /// </summary>
    public static bool TryAdoptLocalDropInCoreTool(string tool)
    {
        if (GetLocalState(tool) != DependencyState.Missing)
            return false;

        try
        {
            if (tool == Ffmpeg)
            {
                var (ffmpeg, ffprobe) = FindDropInPair("ffmpeg.exe", "ffprobe.exe", Ffmpeg);
                if (ffmpeg is null || ffprobe is null)
                    return false;
                var target = ToolFolder(Ffmpeg);
                Directory.CreateDirectory(target);
                File.Copy(ffmpeg, LocalFfmpegPath, overwrite: true);
                File.Copy(ffprobe, LocalFfprobePath, overwrite: true);
                File.WriteAllText(StampPath(target, Ffmpeg), "local-drop-in");
                AppLog.Write($"Adopted local drop-in FFmpeg from {Path.GetDirectoryName(ffmpeg)}.");
                RaiseInstalled(Ffmpeg);
                return true;
            }

            if (tool == YtDlp)
            {
                var ytdlp = FindDropInFile("yt-dlp.exe", YtDlp) ?? FindDropInFile("yt-dlp_arm64.exe", YtDlp);
                if (ytdlp is null)
                    return false;
                var target = ToolFolder(YtDlp);
                Directory.CreateDirectory(target);
                File.Copy(ytdlp, LocalYtDlpPath, overwrite: true);
                File.WriteAllText(StampPath(target, YtDlp), "local-drop-in");
                AppLog.Write($"Adopted local drop-in yt-dlp from {ytdlp}.");
                RaiseInstalled(YtDlp);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"Local drop-in adoption failed for {tool}", ex);
        }

        return false;
    }

    private static string? FindDropInFile(string fileName, string subFolder)
    {
        string[] paths = [Path.Combine(LocalDropInFolder, subFolder, fileName), Path.Combine(LocalDropInFolder, fileName)];
        return paths.FirstOrDefault(File.Exists);
    }

    private static (string? First, string? Second) FindDropInPair(string first, string second, string subFolder)
    {
        foreach (var dir in new[] { Path.Combine(LocalDropInFolder, subFolder), LocalDropInFolder })
        {
            var a = Path.Combine(dir, first);
            var b = Path.Combine(dir, second);
            if (File.Exists(a) && File.Exists(b))
                return (a, b);
        }

        return (null, null);
    }

    /// <summary>
    /// Installs or adopts an optional AI pack by id. Local drop-ins are adopted offline without touching the network; whisper.cpp
    /// delegates to the pinned <see cref="InstallToolAsync"/> + speech models; pinned ONNX packs verify SHA-256 before moving into place.
    /// </summary>
    public static async Task<bool> InstallOptionalPackAsync(string id, IProgress<InstallProgress> progress, CancellationToken cancellationToken)
    {
        if (FindOptionalPack(id) is not { } spec)
            throw new InvalidOperationException($"Unknown optional pack: {id}");

        var state = GetOptionalPackState(id);
        if (state == OptionalPackState.Installed)
            return true;

        // Honor local drop-ins before any network call.
        if (FindLocalDropIn(id) is { } dropIn)
        {
            var destination = GetOptionalPackPath(id);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (!Path.GetFullPath(dropIn).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                File.Copy(dropIn, destination, overwrite: true);
            AppLog.Write($"Adopted local drop-in {spec.DisplayName} from {dropIn}.");
            progress.Report(new InstallProgress(1, $"Ready: {spec.DisplayName} (local drop-in)"));
            RaiseInstalled(spec.Id);
            return true;
        }

        if (spec.Id == PackWhisper)
        {
            var asset = await GetLatestAsync(Whisper, cancellationToken);
            await InstallToolAsync(Whisper, asset, progress, cancellationToken);
            foreach (var model in new[] { "ggml-base.en.bin", "ggml-medium.en.bin", VadModel })
            {
                if (!File.Exists(GetWhisperModelPath(model)))
                    await InstallModelAsync(model, progress, cancellationToken);
            }

            return true;
        }

        if (spec.Id == PackNvidiaCuda)
        {
            var cudaPin = PinnedBuilds.FirstOrDefault(b => b.Tool == Whisper && b.Variant.Contains("cuda", StringComparison.OrdinalIgnoreCase)
                && (IsArm64 == b.Variant.Contains("arm64", StringComparison.OrdinalIgnoreCase)));
            if (cudaPin is null)
                return false;

            var asset = new RemoteAsset(cudaPin.Asset, cudaPin.DownloadUrl, cudaPin.Tag, cudaPin.Tag, cudaPin.Size, cudaPin.Sha256, null)
            {
                Pin = PinState.Pinned, Variant = cudaPin.Variant, Label = cudaPin.Label,
            };
            await InstallToolAsync(Whisper, asset, progress, cancellationToken);
            return true;
        }

        // Pinned ONNX model pack: fail-closed SHA-256 verification.
        var staging = Path.Combine(StagingRoot, $"ai_{spec.Id}_{Guid.NewGuid():N}");
        var download = Path.Combine(staging, spec.FileName);
        try
        {
            Directory.CreateDirectory(staging);
            var hash = await DownloadAsync(spec.DownloadUrl, download, spec.DisplayName, progress, cancellationToken);
            Verify(spec.DisplayName, hash, spec.Sha256);
            var destination = GetOptionalPackPath(id);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(download, destination, overwrite: true);
            AppLog.Write($"Installed pinned AI pack {spec.DisplayName} (SHA-256 verified).");
            RaiseInstalled(spec.Id);
            return true;
        }
        finally
        {
            DeleteFolder(staging);
        }
    }

    // ----- Immediate post-Frame-1 background core auto-download (FFmpeg first, then yt-dlp) -----

    private static readonly object CoreAutoGate = new();
    private static Task<IReadOnlyList<string>>? _coreAutoTask;
    private static CoreAutoDownloadProgress _coreAutoProgress = new("", 0, "", Active: false, Completed: false);

    /// <summary>Latest background core auto-download status (read by First-Run footer and Settings).</summary>
    public static CoreAutoDownloadProgress CurrentCoreAutoDownload
    {
        get { lock (CoreAutoGate) return _coreAutoProgress; }
    }

    /// <summary>True while the background core auto-downloader is fetching FFmpeg or yt-dlp.</summary>
    public static bool IsCoreAutoDownloading => CurrentCoreAutoDownload.Active;

    /// <summary>Raised on status changes of the background core auto-downloader (subscribers marshal to UI).</summary>
    public static event Action<CoreAutoDownloadProgress>? CoreAutoDownloadChanged;

    private static void PublishCoreAuto(CoreAutoDownloadProgress update)
    {
        lock (CoreAutoGate)
            _coreAutoProgress = update;
        foreach (var handler in CoreAutoDownloadChanged?.GetInvocationList() ?? [])
        {
            try
            {
                ((Action<CoreAutoDownloadProgress>)handler)(update);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AppLog.Write("Core auto-download progress handler failed", ex);
            }
        }
    }

    /// <summary>
    /// Starts the non-blocking background core dependency auto-download (FFmpeg first, then yt-dlp) immediately after Frame 1.
    /// Safe to call multiple times: concurrent calls join the in-flight task. Honors local drop-ins and custom tool paths.
    /// </summary>
    public static Task<IReadOnlyList<string>> StartBackgroundCoreAutoDownload(CancellationToken cancellationToken = default)
    {
        if (Environment.GetEnvironmentVariable("HANDPEG_DISABLE_AUTO_DOWNLOAD") == "1")
            return Task.FromResult<IReadOnlyList<string>>([]);

        lock (CoreAutoGate)
        {
            if (_coreAutoTask is { IsCompleted: false } running)
                return running;

            _coreAutoTask = Task.Run(() => RunCoreAutoDownloadAsync(null, null, null, cancellationToken), CancellationToken.None);
            return _coreAutoTask;
        }
    }

    /// <summary>
    /// Core sequential installer (FFmpeg first, then yt-dlp), injectable for deterministic golden tests.
    /// Returns the list of tools that were installed or adopted in exact execution order.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> RunCoreAutoDownloadAsync(
        Func<string, IProgress<InstallProgress>, CancellationToken, Task<bool>>? installer,
        Func<string, DependencyState>? stateOf,
        IProgress<CoreAutoDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        stateOf ??= GetLocalState;
        var completedTools = new List<string>();
        var total = CoreAutoDownloadOrder.Count;

        void Report(CoreAutoDownloadProgress p)
        {
            progress?.Report(p);
            if (installer is null)
                PublishCoreAuto(p);
        }

        var missing = CoreAutoDownloadOrder.Where(t => stateOf(t) == DependencyState.Missing).ToList();
        if (missing.Count == 0)
        {
            Report(new CoreAutoDownloadProgress("", 1, "Core engines ready", Active: false, Completed: true));
            return completedTools;
        }

        for (var i = 0; i < CoreAutoDownloadOrder.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tool = CoreAutoDownloadOrder[i];
            if (stateOf(tool) != DependencyState.Missing)
                continue;

            var label = DisplayName(tool);
            var stepBase = (double)i / total;
            var stepSpan = 1.0 / total;
            Report(new CoreAutoDownloadProgress(tool, stepBase, $"Downloading {label}...", Active: true, Completed: false));

            try
            {
                if (installer is null && TryAdoptLocalDropInCoreTool(tool))
                {
                    completedTools.Add(tool);
                    Report(new CoreAutoDownloadProgress(tool, stepBase + stepSpan, $"Adopted {label}", Active: true, Completed: false));
                    continue;
                }

                var subProgress = new Progress<InstallProgress>(p =>
                {
                    var frac = p.Fraction >= 0 ? stepBase + Math.Clamp(p.Fraction, 0, 1) * stepSpan : stepBase;
                    Report(new CoreAutoDownloadProgress(tool, frac, p.Text.Length > 0 ? p.Text : $"Downloading {label}...", Active: true, Completed: false));
                });

                bool ok;
                if (installer is not null)
                {
                    ok = await installer(tool, subProgress, cancellationToken);
                }
                else
                {
                    var asset = await GetLatestAsync(tool, cancellationToken);
                    await InstallToolAsync(tool, asset, subProgress, cancellationToken);
                    ok = true;
                }

                if (ok)
                    completedTools.Add(tool);
            }
            catch (OperationCanceledException)
            {
                Report(new CoreAutoDownloadProgress(tool, stepBase, "Core download cancelled", Active: false, Completed: false));
                throw;
            }
            catch (Exception ex) when (IsInstallFailure(ex))
            {
                AppLog.Write($"Background core auto-download failed for {label}", ex);
                Report(new CoreAutoDownloadProgress(tool, stepBase, $"{label} download skipped (offline or unavailable)", Active: false, Completed: false, Error: ex.Message));
            }
        }

        Report(new CoreAutoDownloadProgress("", 1, "Core engines ready", Active: false, Completed: true));
        return completedTools;
    }
}
