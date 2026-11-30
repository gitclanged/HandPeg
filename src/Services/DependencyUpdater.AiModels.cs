using System.IO;
using HandPegApp.Compositor.AiBridge;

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

    /// <summary>Managed folder for pinned ONNX AI models (shared with <see cref="AiModels.Folder"/> and HandPeg.AiWorker.exe).</summary>
    public static string AiModelsRoot => AiModels.Folder;

    /// <summary>
    /// Local drop-in folder where offline/advanced users can place pre-fetched tools or ONNX models. Recognized without network access.
    /// </summary>
    public static string LocalDropInFolder => Path.Combine(AppPaths.Deps, "drop-in");

    /// <summary>Maps an optional ONNX pack id to its canonical <see cref="AiModelId"/> manifest entry, or null for non-ONNX packs.</summary>
    internal static AiModelId? OptionalPackModelId(string id) => id switch
    {
        _ when id.Equals(PackEdgeSam, StringComparison.OrdinalIgnoreCase) => AiModelId.EdgeSam,
        _ when id.Equals(PackRife, StringComparison.OrdinalIgnoreCase) => AiModelId.Rife,
        _ when id.Equals(PackDeepFilterNet3, StringComparison.OrdinalIgnoreCase) => AiModelId.DeepFilterNet3,
        _ => null,
    };

    private static OptionalDependencySpec ModelPack(string id, string displayName, string category, OptionalPackKind kind, AiModelId modelId, string subFolder, string summary)
    {
        var model = AiModels.Of(modelId);
        var primary = model.Files[0];
        return new(id, displayName, category, kind, primary.Name, subFolder, primary.Url!, primary.Sha256!,
            model.Files.Sum(f => f.Bytes), RequiresNvidiaCuda: false, DefaultSelected: false, summary);
    }

    /// <summary>
    /// Pure-C# pinned optional AI models &amp; runtime packs offered on First-Run Screen 1 (whisper.cpp, EdgeSAM/SAM-2, RIFE,
    /// DeepFilterNet3, optional NVIDIA CUDA pack). SHA-256 and byte-size pinned via <see cref="AiModels"/>; local drop-ins override download.
    /// </summary>
    public static IReadOnlyList<OptionalDependencySpec> OptionalPacks { get; } =
    [
        new(PackWhisper, "whisper.cpp + Speech Models", "Auto-Captions", OptionalPackKind.SpeechEngine,
            "whisper.exe", Whisper,
            "https://github.com/ggml-org/whisper.cpp/releases/tag/b5454",
            "6ba69e3482d7826214f90a6a9c84ca07782aec1e1d0c6a7c30c994fd5d816ccb",
            1_650L * 1024 * 1024, RequiresNvidiaCuda: false, DefaultSelected: true,
            "Local speech-to-text captions with Base, Medium, and VAD models"),
        ModelPack(PackEdgeSam, "EdgeSAM / SAM-2", "AI Masking", OptionalPackKind.VisionModel,
            AiModelId.EdgeSam, "edgesam",
            "One-click subject cutout and motion-tracked object masks"),
        ModelPack(PackRife, "RIFE 4.26", "Smooth Slow-Mo", OptionalPackKind.FrameInterpolation,
            AiModelId.Rife, "rife",
            "Neural optical-flow frame interpolation for smooth slow motion"),
        ModelPack(PackDeepFilterNet3, "DeepFilterNet3", "Voice Isolate", OptionalPackKind.AudioDenoise,
            AiModelId.DeepFilterNet3, "deepfilternet3",
            "Real-time neural voice isolation and background noise removal"),
        new(PackNvidiaCuda, "NVIDIA CUDA Pack", "GPU Runtime", OptionalPackKind.GpuRuntime,
            "ggml-cuda.dll", "cuda",
            "https://github.com/ggml-org/whisper.cpp/releases/download/b5454/whisper-bin-win-cuda-12.4.0-x64.zip",
            "afef0b881c500958921c3f5523b50e59ee2ec9b6f5cbd25b324c51ed308a957a",
            684_913_404L, RequiresNvidiaCuda: true, DefaultSelected: false,
            "Optional CUDA acceleration runtime for NVIDIA graphics cards"),
    ];

    private static bool NonEmptyFile(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };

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
        if (spec.Id == PackWhisper)
            return WhisperPath;
        if (spec.Id == PackNvidiaCuda)
            return Path.Combine(ToolFolder(Whisper), spec.FileName);
        return Path.Combine(AiModels.Folder, spec.FileName);
    }

    private static string? FindDropInCandidate(OptionalDependencySpec spec, string fileName)
    {
        string[] candidates =
        [
            Path.Combine(LocalDropInFolder, fileName),
            Path.Combine(LocalDropInFolder, spec.SubFolder, fileName),
            Path.Combine(LocalDropInFolder, spec.Id, fileName),
        ];
        return candidates.FirstOrDefault(NonEmptyFile);
    }

    /// <summary>
    /// Finds a non-empty user-provided local drop-in file for <paramref name="id"/> under <see cref="LocalDropInFolder"/>; null if none
    /// exists (or if a multi-file ONNX pack is missing any required file). Rejects 0-byte files and never modifies user files.
    /// </summary>
    public static string? FindLocalDropIn(string id)
    {
        if (FindOptionalPack(id) is not { } spec)
            return null;

        if (OptionalPackModelId(spec.Id) is { } modelId)
        {
            var missing = AiDownloads.Missing(AiModels.Of(modelId).Files, AiModels.Folder);
            if (missing.Count == 0)
                return null;
            string? first = null;
            foreach (var file in missing)
            {
                if (FindDropInCandidate(spec, file.Name) is not { } found)
                    return null;
                first ??= found;
            }

            return first;
        }

        return FindDropInCandidate(spec, spec.FileName);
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

        if (OptionalPackModelId(spec.Id) is { } modelId)
        {
            if (AiModels.Installed(modelId))
                return OptionalPackState.Installed;
            return FindLocalDropIn(id) is not null ? OptionalPackState.LocalDropIn : OptionalPackState.Missing;
        }

        if (NonEmptyFile(GetOptionalPackPath(id)))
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
        return paths.FirstOrDefault(NonEmptyFile);
    }

    private static (string? First, string? Second) FindDropInPair(string first, string second, string subFolder)
    {
        foreach (var dir in new[] { Path.Combine(LocalDropInFolder, subFolder), LocalDropInFolder })
        {
            var a = Path.Combine(dir, first);
            var b = Path.Combine(dir, second);
            if (NonEmptyFile(a) && NonEmptyFile(b))
                return (a, b);
        }

        return (null, null);
    }

    // Copies any non-empty user drop-in files for an ONNX model into AiModels.Folder without overwriting existing non-empty files.
    private static int AdoptModelDropIns(OptionalDependencySpec spec, AiModelId modelId)
    {
        var adopted = 0;
        Directory.CreateDirectory(AiModels.Folder);
        foreach (var file in AiModels.Of(modelId).Files)
        {
            if (AiModels.Present(AiModels.Folder, file))
                continue;
            if (FindDropInCandidate(spec, file.Name) is not { } dropIn)
                continue;
            var destination = Path.Combine(AiModels.Folder, file.Name);
            if (new FileInfo(destination) is { Exists: true, Length: 0 })
                File.Delete(destination);
            if (!Path.GetFullPath(dropIn).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                File.Copy(dropIn, destination, overwrite: false);
            adopted++;
        }

        return adopted;
    }

    /// <summary>
    /// Installs or adopts an optional AI pack by id. Local drop-ins are adopted offline without touching the network or overwriting
    /// existing non-empty files; whisper.cpp delegates to pinned <see cref="InstallToolAsync"/> + speech models; ONNX model packs route
    /// through <see cref="AiDownloads"/> + <see cref="AiModels"/> (fail-closed SHA-256 and exact byte-size pins, rejecting 0-byte files).
    /// </summary>
    public static async Task<bool> InstallOptionalPackAsync(string id, IProgress<InstallProgress> progress, CancellationToken cancellationToken)
    {
        if (FindOptionalPack(id) is not { } spec)
            throw new InvalidOperationException($"Unknown optional pack: {id}");

        var state = GetOptionalPackState(id);
        if (state == OptionalPackState.Installed)
            return true;

        // ONNX model packs (EdgeSAM, RIFE, DeepFilterNet3): adopt non-empty drop-ins first, then install missing files via AiDownloads.
        if (OptionalPackModelId(spec.Id) is { } modelId)
        {
            var adopted = AdoptModelDropIns(spec, modelId);
            if (AiModels.Installed(modelId))
            {
                AppLog.Write($"Adopted local drop-in {spec.DisplayName} ({adopted} file(s)) into {AiModels.Folder}.");
                progress.Report(new InstallProgress(1, $"Ready: {spec.DisplayName} (local drop-in)"));
                RaiseInstalled(spec.Id);
                return true;
            }

            await AiDownloads.InstallRuntimeAsync(progress, cancellationToken).ConfigureAwait(false);
            await AiDownloads.InstallModelAsync(modelId, progress, cancellationToken).ConfigureAwait(false);
            if (!AiModels.Installed(modelId))
                throw new InvalidDataException($"{spec.DisplayName} installation was incomplete.");
            AppLog.Write($"Installed pinned AI pack {spec.DisplayName} via AiDownloads (SHA-256 verified).");
            RaiseInstalled(spec.Id);
            return true;
        }

        // Honor non-empty local drop-ins before any network call (without overwriting existing non-empty files).
        if (FindLocalDropIn(id) is { } dropIn)
        {
            var destination = GetOptionalPackPath(id);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (!NonEmptyFile(destination))
            {
                if (new FileInfo(destination) is { Exists: true, Length: 0 })
                    File.Delete(destination);
                if (!Path.GetFullPath(dropIn).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                    File.Copy(dropIn, destination, overwrite: false);
            }

            AppLog.Write($"Adopted local drop-in {spec.DisplayName} from {dropIn}.");
            progress.Report(new InstallProgress(1, $"Ready: {spec.DisplayName} (local drop-in)"));
            RaiseInstalled(spec.Id);
            return true;
        }

        if (spec.Id is PackWhisper or PackNvidiaCuda)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var tracked = WorkScheduler.Track(new WorkSpec($"Downloading {spec.DisplayName}", WorkLane.Interactive) { Key = $"dep-pack:{spec.Id}" }, linked);
            var token = linked.Token;
            var relay = new Progress<InstallProgress>(p =>
            {
                progress.Report(p);
                tracked.Report(p.Fraction, p.Text);
            });
            try
            {
                return await WorkScheduler.RunTrackedScopeAsync(async () =>
                {
                    if (spec.Id == PackWhisper)
                    {
                        var asset = await GetLatestAsync(Whisper, token);
                        await InstallToolAsync(Whisper, asset, relay, token);
                        foreach (var model in new[] { "ggml-base.en.bin", "ggml-medium.en.bin", VadModel })
                        {
                            if (!NonEmptyFile(GetWhisperModelPath(model)))
                                await InstallModelAsync(model, relay, token);
                        }

                        tracked.Complete(WorkState.Done, $"Installed {spec.DisplayName}");
                        return true;
                    }

                    var cudaPin = PinnedBuilds.FirstOrDefault(b => b.Tool == Whisper && b.Variant.Contains("cuda", StringComparison.OrdinalIgnoreCase)
                        && (IsArm64 == b.Variant.Contains("arm64", StringComparison.OrdinalIgnoreCase)));
                    if (cudaPin is null)
                    {
                        tracked.Complete(WorkState.Failed, "No pinned CUDA build");
                        return false;
                    }

                    var cudaAsset = new RemoteAsset(cudaPin.Asset, cudaPin.DownloadUrl, cudaPin.Tag, cudaPin.Tag, cudaPin.Size, cudaPin.Sha256, null)
                    {
                        Pin = PinState.Pinned, Variant = cudaPin.Variant, Label = cudaPin.Label,
                    };
                    await InstallToolAsync(Whisper, cudaAsset, relay, token);
                    tracked.Complete(WorkState.Done, $"Installed {spec.DisplayName}");
                    return true;
                });
            }
            catch (OperationCanceledException)
            {
                tracked.Complete(WorkState.Cancelled, "Cancelled");
                throw;
            }
            catch (Exception)
            {
                tracked.Complete(WorkState.Failed, "Download failed");
                throw;
            }
        }

        return false;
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

        using var linked = installer is null ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        using var tracked = linked is not null
            ? WorkScheduler.Track(new WorkSpec("Downloading core engines", WorkLane.Interactive) { Key = "core-auto-download" }, linked)
            : null;
        var token = linked?.Token ?? cancellationToken;

        void ReportAll(CoreAutoDownloadProgress p)
        {
            Report(p);
            tracked?.Report(p.Fraction, p.Text);
        }

        var failedTools = new List<(string Tool, string Label, string Error)>();
        Task<IReadOnlyList<string>> RunBodyAsync() => WorkScheduler.RunTrackedScopeAsync<IReadOnlyList<string>>(async () =>
        {
            for (var i = 0; i < CoreAutoDownloadOrder.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var tool = CoreAutoDownloadOrder[i];
                if (stateOf(tool) != DependencyState.Missing)
                    continue;

                var label = DisplayName(tool);
                var stepBase = (double)i / total;
                var stepSpan = 1.0 / total;
                ReportAll(new CoreAutoDownloadProgress(tool, stepBase, $"Downloading {label}...", Active: true, Completed: false));

                try
                {
                    if (installer is null && TryAdoptLocalDropInCoreTool(tool))
                    {
                        completedTools.Add(tool);
                        ReportAll(new CoreAutoDownloadProgress(tool, stepBase + stepSpan, $"Adopted {label}", Active: true, Completed: false));
                        continue;
                    }

                    var subProgress = new Progress<InstallProgress>(p =>
                    {
                        var frac = p.Fraction >= 0 ? stepBase + Math.Clamp(p.Fraction, 0, 1) * stepSpan : stepBase;
                        ReportAll(new CoreAutoDownloadProgress(tool, frac, p.Text.Length > 0 ? p.Text : $"Downloading {label}...", Active: true, Completed: false));
                    });

                    bool ok;
                    if (installer is not null)
                    {
                        ok = await installer(tool, subProgress, token);
                    }
                    else
                    {
                        var asset = await GetLatestAsync(tool, token);
                        await InstallToolAsync(tool, asset, subProgress, token);
                        ok = true;
                    }

                    if (ok)
                    {
                        completedTools.Add(tool);
                    }
                    else
                    {
                        var reason = $"{label} installation did not complete";
                        failedTools.Add((tool, label, reason));
                        ReportAll(new CoreAutoDownloadProgress(tool, stepBase, $"{label} install failed.", Active: false, Completed: false, Error: reason));
                    }
                }
                catch (OperationCanceledException)
                {
                    ReportAll(new CoreAutoDownloadProgress(tool, stepBase, "Core download cancelled", Active: false, Completed: false));
                    tracked?.Complete(WorkState.Cancelled, "Cancelled");
                    throw;
                }
                catch (Exception ex) when (IsInstallFailure(ex))
                {
                    AppLog.Write($"Background core auto-download failed for {label}", ex);
                    failedTools.Add((tool, label, ex.Message));
                    ReportAll(new CoreAutoDownloadProgress(tool, stepBase, $"{label} install failed (offline or unavailable).", Active: false, Completed: false, Error: ex.Message));
                }
            }

            if (failedTools.Count > 0)
            {
                var names = string.Join(" and ", failedTools.Select(f => f.Label));
                ReportAll(new CoreAutoDownloadProgress(failedTools[0].Tool, 0, $"{names} install failed.", Active: false, Completed: false, Error: failedTools[0].Error));
                tracked?.Complete(WorkState.Failed, $"{names} install failed.");
            }
            else
            {
                ReportAll(new CoreAutoDownloadProgress("", 1, "Core engines ready", Active: false, Completed: true));
                tracked?.Complete(WorkState.Done, "Core engines ready");
            }

            return completedTools;
        });

        return await RunBodyAsync();
    }
}
