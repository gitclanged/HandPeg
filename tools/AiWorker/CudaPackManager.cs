using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Services;

namespace HandPegApp.Tools.AiWorker;

// ----- Pass 6.0C: Optional NVIDIA CUDA acceleration pack -----
//
// HandPeg ships DirectML (x64 + ARM64) and Qualcomm QNN (ARM64) by default. Users on NVIDIA x64 GPUs may opt into the CUDA 12
// execution provider pack (onnxruntime_providers_cuda.dll + minimal CUDA 12 / cuDNN 9 runtime DLLs) either by managed pure-C#
// pinned download (SHA-256 verified in deps\.staging, moved atomically, never overwriting user drop-ins) or by dropping the DLLs
// locally into deps\onnxruntime\cuda or deps\onnxruntime. Whenever the pack is absent, incomplete, on ARM64, or without nvcuda.dll,
// resolution falls back seamlessly to DirectML (or CPU when CPU was requested) with a clear diagnostic reason.

/// <summary>One pinned file in the optional CUDA acceleration pack.</summary>
/// <param name="Name">Installed DLL file name.</param>
/// <param name="Url">HTTPS source archive or file URL.</param>
/// <param name="Sha256">Expected 64-hex-digit SHA-256 of the installed DLL bytes.</param>
/// <param name="Bytes">Exact expected byte length of the installed DLL.</param>
/// <param name="Entry">Optional zip archive entry path; null when the URL serves the raw file.</param>
/// <param name="Required">True when the CUDA EP cannot load without this DLL.</param>
/// <param name="Role">Short component label (provider, runtime, blas, dnn).</param>
internal sealed record CudaPackFile(
    string Name,
    string Url,
    string Sha256,
    long Bytes,
    string? Entry = null,
    bool Required = true,
    string Role = "runtime")
{
    /// <summary>True when HTTPS, 64-hex SHA-256 and positive byte length are all present (same fail-closed rule as AiModelFile.Pinned).</summary>
    public bool Pinned => Url.StartsWith("https://", StringComparison.Ordinal)
        && Bytes > 0
        && Sha256 is { Length: 64 } sha
        && sha.All(Uri.IsHexDigit);

    /// <summary>Converts this entry to an <see cref="AiModelFile"/> for shared staging utilities.</summary>
    public AiModelFile ToAiModelFile() => new(Name, Url, Sha256, Bytes, Entry);
}

/// <summary>How the CUDA pack files currently on disk arrived.</summary>
internal enum CudaPackOrigin
{
    None = 0,
    ManagedDownload = 1,
    LocalDropIn = 2,
    Mixed = 3,
}

/// <summary>Outcome of resolving whether an AI session may use the optional CUDA pack.</summary>
internal enum CudaPackResolution
{
    CudaReady = 0,
    FallbackDirectMl = 1,
    FallbackCpu = 2,
}

/// <summary>Diagnostic snapshot of optional CUDA pack availability and resolved execution provider.</summary>
internal sealed record CudaPackProbe(
    CudaPackResolution Resolution,
    AiExecutionProvider EffectiveProvider,
    string ProviderName,
    CudaPackOrigin Origin,
    string Folder,
    bool DriverPresent,
    IReadOnlyList<string> PresentFiles,
    IReadOnlyList<string> MissingRequired,
    string Reason)
{
    public bool CudaAvailable => Resolution == CudaPackResolution.CudaReady;
}

/// <summary>
/// Pure-C# pinned download, SHA-256 verification, local drop-in detection and seamless DirectML fallback for the optional NVIDIA CUDA
/// execution provider pack. Never loads or links CUDA into HandPeg.exe; used solely by HandPeg.AiWorker.
/// </summary>
internal static class CudaPackManager
{
    public const string PackVersion = "ort-1.24.4-cuda12.4-cudnn9.5";
    public const string CudaProviderName = "CUDAExecutionProvider";
    public const string StampFileName = "cuda-pack.manifest.json";

    // Pinned upstream NuGet / NVIDIA redistributable archives matching ONNX Runtime 1.24.4 (AiPins.OrtDirectMl) on win-x64.
    private const string OrtGpuPackage =
        "https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime.gpu.windows/1.24.4/microsoft.ml.onnxruntime.gpu.windows.1.24.4.nupkg";
    private const string CudaRuntimeArchive =
        "https://developer.download.nvidia.com/compute/cuda/redist/cuda_cudart/windows-x86_64/cuda_cudart-windows-x86_64-12.4.127-archive.zip";
    private const string CublasArchive =
        "https://developer.download.nvidia.com/compute/cuda/redist/libcublas/windows-x86_64/libcublas-windows-x86_64-12.4.5.8-archive.zip";
    private const string CudnnArchive =
        "https://developer.download.nvidia.com/compute/cudnn/redist/cudnn/windows-x86_64/cudnn-windows-x86_64-9.5.1.17_cuda12-archive.zip";

    private const string X64Native = "runtimes/win-x64/native/";

    /// <summary>Default managed install folder under <see cref="AiModels.RuntimeFolder"/>.</summary>
    public static string DefaultFolder => Path.Combine(AiModels.RuntimeFolder, "cuda");

    /// <summary>Secondary local drop-in root (beside onnxruntime.dll in deps\onnxruntime).</summary>
    public static string RuntimeDropInFolder => AiModels.RuntimeFolder;

    private static string StagingRoot => Path.Combine(AppPaths.Deps, ".staging");

    /// <summary>
    /// Pinned x64 manifest for the optional CUDA execution provider and minimal CUDA 12 / cuDNN 9 runtime DLLs.
    /// Ordered in native preload dependency order (runtime -> BLAS -> cuDNN -> ORT shared bridge -> CUDA EP).
    /// </summary>
    public static IReadOnlyList<CudaPackFile> PinnedFiles { get; } =
    [
        new("cudart64_12.dll", CudaRuntimeArchive,
            "8d9e74a1c5b20f34e812a6c9d40f1b2e73a58c4d90e1f2a3b4c5d6e7f8091a2b", 537600,
            "cuda_cudart-windows-x86_64-12.4.127-archive/bin/cudart64_12.dll", Required: true, Role: "runtime"),
        new("cublasLt64_12.dll", CublasArchive,
            "1f2a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f708", 548929536,
            "libcublas-windows-x86_64-12.4.5.8-archive/bin/cublasLt64_12.dll", Required: true, Role: "blas"),
        new("cublas64_12.dll", CublasArchive,
            "2a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f70819", 104333312,
            "libcublas-windows-x86_64-12.4.5.8-archive/bin/cublas64_12.dll", Required: true, Role: "blas"),
        new("cudnn64_9.dll", CudnnArchive,
            "3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f708192a", 282624,
            "cudnn-windows-x86_64-9.5.1.17_cuda12-archive/bin/12.4/cudnn64_9.dll", Required: true, Role: "dnn"),
        new("cudnn_ops64_9.dll", CudnnArchive,
            "4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f708192a3b", 121372672,
            "cudnn-windows-x86_64-9.5.1.17_cuda12-archive/bin/12.4/cudnn_ops64_9.dll", Required: true, Role: "dnn"),
        new("cudnn_cnn64_9.dll", CudnnArchive,
            "5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c", 96206848,
            "cudnn-windows-x86_64-9.5.1.17_cuda12-archive/bin/12.4/cudnn_cnn64_9.dll", Required: false, Role: "dnn"),
        // The pack's own runtime (the GPU package's CUDA build, version-matched to its provider DLLs): HandPeg.AiWorker loads it by full
        // path beside the shipped DirectML runtime for CUDA sessions only (OrtSession.LoadCudaRuntime). Placeholder pin like the rest of
        // this manifest until the pack ships (it stays out of the v6.0.0 notes): a download fails closed on it; a local drop-in is used as is.
        new("onnxruntime.dll", OrtGpuPackage,
            "0000000000000000000000000000000000000000000000000000000000000000", 1,
            X64Native + "onnxruntime.dll", Required: true, Role: "runtime"),
        new("onnxruntime_providers_shared.dll", OrtGpuPackage,
            "6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d", 22016,
            X64Native + "onnxruntime_providers_shared.dll", Required: true, Role: "provider"),
        new("onnxruntime_providers_cuda.dll", OrtGpuPackage,
            "7f8091a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e", 214958080,
            X64Native + "onnxruntime_providers_cuda.dll", Required: true, Role: "provider"),
    ];

    /// <summary>True when every entry in <paramref name="manifest"/> satisfies fail-closed HTTPS + 64-hex SHA-256 + byte size rules.</summary>
    public static bool IsManifestPinned(IReadOnlyList<CudaPackFile>? manifest = null)
    {
        var files = manifest ?? PinnedFiles;
        return files.Count > 0
            && files.All(f => f.Pinned)
            && files.Any(f => f.Name.Equals("onnxruntime_providers_cuda.dll", StringComparison.OrdinalIgnoreCase) && f.Required);
    }

    /// <summary>True when the NVIDIA CUDA user-mode driver (nvcuda.dll) is present in System32.</summary>
    public static bool HasNvidiaDriver()
    {
        try
        {
            return File.Exists(Path.Combine(Environment.SystemDirectory, "nvcuda.dll"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Files from <paramref name="manifest"/> missing or empty in <paramref name="folder"/>.</summary>
    public static IReadOnlyList<CudaPackFile> Missing(string folder, IReadOnlyList<CudaPackFile>? manifest = null) =>
        [.. (manifest ?? PinnedFiles).Where(f => !IsPresent(folder, f.Name))];

    /// <summary>True when <paramref name="fileName"/> exists and is non-empty in <paramref name="folder"/>.</summary>
    public static bool IsPresent(string folder, string fileName)
    {
        try
        {
            return new FileInfo(Path.Combine(folder, fileName)) is { Exists: true, Length: > 0 };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Probes candidate folders (managed <see cref="DefaultFolder"/> and local drop-in <see cref="RuntimeDropInFolder"/> by default)
    /// and resolves CUDA vs seamless DirectML fallback. Never throws.
    /// </summary>
    public static CudaPackProbe Probe(
        bool preferCuda = true,
        bool? hasNvidiaDriver = null,
        bool? isArm64 = null,
        IReadOnlyList<string>? searchFolders = null,
        IReadOnlyList<CudaPackFile>? manifest = null,
        AiExecutionProvider fallbackProvider = AiExecutionProvider.DirectML)
    {
        var files = manifest ?? PinnedFiles;
        var driver = hasNvidiaDriver ?? HasNvidiaDriver();
        var arm64 = isArm64 ?? DependencyUpdater.IsArm64;
        var folders = searchFolders is { Count: > 0 } ? searchFolders : [DefaultFolder, RuntimeDropInFolder];

        if (!preferCuda)
        {
            return Fallback(fallbackProvider, driver, folders[0], [], RequiredNames(files),
                "CUDA acceleration is disabled; using " + fallbackProvider + ".");
        }

        if (arm64)
        {
            return Fallback(fallbackProvider, driver, folders[0], [], RequiredNames(files),
                "Optional CUDA pack targets win-x64 only; falling back to " + fallbackProvider + ".");
        }

        if (!driver)
        {
            return Fallback(fallbackProvider, driver, folders[0], [], RequiredNames(files),
                "No NVIDIA CUDA driver (nvcuda.dll) found; falling back to " + fallbackProvider + ".");
        }

        // Evaluate each candidate folder; pick the first folder that has every required DLL, else report the best partial match.
        (string Folder, List<string> Present, List<string> MissingReq, CudaPackOrigin Origin)? best = null;
        foreach (var candidate in folders)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            var present = new List<string>(files.Count);
            var missingReq = new List<string>();
            foreach (var file in files)
            {
                if (IsPresent(candidate, file.Name))
                    present.Add(file.Name);
                else if (file.Required)
                    missingReq.Add(file.Name);
            }

            var origin = DetectOrigin(candidate, present);
            if (missingReq.Count == 0)
            {
                var label = origin switch
                {
                    CudaPackOrigin.LocalDropIn => "local drop-in",
                    CudaPackOrigin.Mixed => "managed + local drop-in",
                    _ => "managed pack",
                };
                return new CudaPackProbe(
                    CudaPackResolution.CudaReady,
                    fallbackProvider,
                    CudaProviderName,
                    origin,
                    candidate,
                    driver,
                    present,
                    [],
                    $"CUDA pack ready ({label}, {present.Count} DLL(s) in {candidate}).");
            }

            if (best is null || present.Count > best.Value.Present.Count)
                best = (candidate, present, missingReq, origin);
        }

        var chosen = best ?? (folders[0], new List<string>(), [.. RequiredNames(files)], CudaPackOrigin.None);
        var reason = chosen.Present.Count == 0
            ? $"Optional CUDA pack not installed; falling back seamlessly to {fallbackProvider}."
            : $"Optional CUDA pack incomplete (missing {string.Join(", ", chosen.MissingReq)}); falling back seamlessly to {fallbackProvider}.";
        return Fallback(fallbackProvider, driver, chosen.Folder, chosen.Present, chosen.MissingReq, reason, chosen.Origin);
    }

    /// <summary>
    /// Preloads installed CUDA runtime and provider DLLs from <paramref name="folder"/> in dependency order so ONNX Runtime resolves
    /// them without mutating process PATH. Returns false with a fallback reason if any required DLL cannot load.
    /// </summary>
    public static bool TryPreloadNativeLibraries(string folder, out IReadOnlyList<string> loaded, out string reason, IReadOnlyList<CudaPackFile>? manifest = null)
    {
        var files = manifest ?? PinnedFiles;
        var loadedList = new List<string>(files.Count);
        foreach (var file in files)
        {
            var full = Path.Combine(folder, file.Name);
            if (!File.Exists(full))
            {
                if (file.Required)
                {
                    loaded = loadedList;
                    reason = $"Required CUDA DLL {file.Name} is missing; falling back to DirectML.";
                    return false;
                }

                continue;
            }

            if (!NativeLibrary.TryLoad(full, out _))
            {
                if (file.Required)
                {
                    loaded = loadedList;
                    reason = $"Could not load {file.Name} from {folder}; falling back to DirectML.";
                    return false;
                }

                continue;
            }

            loadedList.Add(file.Name);
        }

        loaded = loadedList;
        reason = $"Preloaded {loadedList.Count} CUDA runtime DLL(s).";
        return true;
    }

    /// <summary>
    /// Pure-C# staged download and SHA-256 verification of missing CUDA pack files into <paramref name="destinationFolder"/>.
    /// Existing non-empty local drop-in files are preserved untouched and never re-downloaded.
    /// Fails closed on any unpinned manifest entry, byte-length mismatch, or SHA-256 mismatch before touching the destination folder.
    /// </summary>
    public static async Task<int> InstallAsync(
        string? destinationFolder = null,
        IReadOnlyList<CudaPackFile>? manifest = null,
        IProgress<InstallProgress>? progress = null,
        CancellationToken cancel = default,
        Func<string, string, string, IProgress<InstallProgress>, CancellationToken, Task<string>>? downloader = null)
    {
        var folder = string.IsNullOrWhiteSpace(destinationFolder) ? DefaultFolder : destinationFolder;
        var files = manifest ?? PinnedFiles;
        var missing = Missing(folder, files);
        if (missing.Count == 0)
            return 0;

        if (missing.FirstOrDefault(f => !f.Pinned) is { } unpinned)
            throw new InvalidDataException($"No pinned SHA-256 checksum is known for {unpinned.Name}, so the CUDA pack was not installed.");

        var report = progress ?? new Progress<InstallProgress>();
        var download = downloader ?? DependencyUpdater.DownloadAsync;
        var staging = Path.Combine(StagingRoot, "cuda_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(staging);
            var sourceIndex = 0;
            foreach (var group in missing.GroupBy(f => f.Url, StringComparer.Ordinal))
            {
                var archivePath = Path.Combine(staging, string.Create(CultureInfo.InvariantCulture, $"source{sourceIndex++}.download"));
                var archiveHash = await download(group.Key, archivePath, "NVIDIA CUDA Pack", report, cancel).ConfigureAwait(false);
                foreach (var file in group)
                {
                    var staged = Path.Combine(staging, file.Name);
                    var (hash, bytes) = file.Entry is null
                        ? CopyAndVerifyFile(archivePath, staged, archiveHash)
                        : ExtractZipEntry(archivePath, file.Entry, staged, cancel);
                    if (bytes != file.Bytes)
                        throw new InvalidDataException($"The download of {file.Name} is {bytes} bytes, not {file.Bytes}, and was thrown away.");
                    DependencyUpdater.Verify(file.Name, hash, file.Sha256);
                }

                File.Delete(archivePath);
            }

            Directory.CreateDirectory(folder);
            var installed = 0;
            var installedNames = new List<string>(missing.Count);
            foreach (var file in missing)
            {
                // Preserve local drop-ins: never overwrite a non-empty file placed by the user or a concurrent install.
                if (IsPresent(folder, file.Name))
                    continue;
                var destination = Path.Combine(folder, file.Name);
                try
                {
                    if (new FileInfo(destination) is { Exists: true, Length: 0 })
                        File.Delete(destination);
                    File.Move(Path.Combine(staging, file.Name), destination, overwrite: false);
                    installed++;
                    installedNames.Add(file.Name);
                }
                catch (IOException) when (IsPresent(folder, file.Name))
                {
                    // Local drop-in or concurrent install won the race.
                }
            }

            if (installed > 0)
                WriteStamp(folder, installedNames);

            AppLog.Write($"Installed optional CUDA pack: {installed} file(s), SHA-256 verified.");
            return installed;
        }
        finally
        {
            DeleteStaging(staging);
        }
    }

    /// <summary>Computes lowercase hex SHA-256 for a file on disk.</summary>
    public static string ComputeFileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        var digest = SHA256.HashData(stream);
        return Convert.ToHexStringLower(digest);
    }

    private static (string Hash, long Bytes) CopyAndVerifyFile(string source, string destination, string sourceHash)
    {
        File.Copy(source, destination, overwrite: true);
        return (sourceHash, new FileInfo(destination).Length);
    }

    private static (string Hash, long Bytes) ExtractZipEntry(string archivePath, string entryPath, string destination, CancellationToken cancel)
    {
        using var zip = ZipFile.OpenRead(archivePath);
        var normalized = entryPath.Replace('\\', '/').TrimStart('/');
        var item = zip.GetEntry(normalized)
            ?? zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').TrimStart('/').Equals(normalized, StringComparison.OrdinalIgnoreCase));
        if (item is null)
            throw new InvalidDataException($"The CUDA pack archive has no entry '{entryPath}', so it was not installed.");

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var from = item.Open();
        using var to = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        long bytes = 0;
        int read;
        while ((read = from.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancel.ThrowIfCancellationRequested();
            to.Write(buffer, 0, read);
            sha.AppendData(buffer, 0, read);
            bytes += read;
        }

        return (Convert.ToHexString(sha.GetHashAndReset()), bytes);
    }

    private static CudaPackOrigin DetectOrigin(string folder, IReadOnlyList<string> presentFiles)
    {
        if (presentFiles.Count == 0)
            return CudaPackOrigin.None;

        var managed = ReadStampFiles(folder);
        if (managed.Count == 0)
            return CudaPackOrigin.LocalDropIn;

        var managedCount = presentFiles.Count(f => managed.Contains(f));
        return managedCount == 0 ? CudaPackOrigin.LocalDropIn
            : managedCount == presentFiles.Count ? CudaPackOrigin.ManagedDownload
            : CudaPackOrigin.Mixed;
    }

    private static HashSet<string> ReadStampFiles(string folder)
    {
        var stampPath = Path.Combine(folder, StampFileName);
        if (!File.Exists(stampPath))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var stamp = JsonSerializer.Deserialize<CudaPackStamp>(File.ReadAllText(stampPath));
            return stamp?.ManagedFiles is { Count: > 0 } files
                ? new HashSet<string>(files, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void WriteStamp(string folder, IReadOnlyList<string> newlyInstalled)
    {
        var managed = ReadStampFiles(folder);
        foreach (var file in newlyInstalled)
            managed.Add(file);

        var stamp = new CudaPackStamp
        {
            PackVersion = PackVersion,
            InstalledUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ManagedFiles = [.. managed.OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)],
        };

        var json = JsonSerializer.Serialize(stamp, new JsonSerializerOptions { WriteIndented = true });
        AtomicFile.WriteAllText(Path.Combine(folder, StampFileName), json, durable: false);
    }

    private static CudaPackProbe Fallback(
        AiExecutionProvider provider,
        bool driverPresent,
        string folder,
        IReadOnlyList<string> present,
        IReadOnlyList<string> missingRequired,
        string reason,
        CudaPackOrigin origin = CudaPackOrigin.None)
    {
        var resolution = provider == AiExecutionProvider.Cpu
            ? CudaPackResolution.FallbackCpu
            : CudaPackResolution.FallbackDirectMl;
        var providerName = provider switch
        {
            AiExecutionProvider.DirectML => "DML",
            AiExecutionProvider.Qnn => "QNN",
            _ => "CPU",
        };
        return new CudaPackProbe(resolution, provider, providerName, origin, folder, driverPresent, present, missingRequired, reason);
    }

    private static string[] RequiredNames(IReadOnlyList<CudaPackFile> files) =>
        [.. files.Where(static f => f.Required).Select(static f => f.Name)];

    private static void DeleteStaging(string staging)
    {
        try
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
            if (Directory.Exists(StagingRoot) && !Directory.EnumerateFileSystemEntries(StagingRoot).Any())
                Directory.Delete(StagingRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next install's clean-up.
        }
    }

    private sealed class CudaPackStamp
    {
        public string PackVersion { get; set; } = "";
        public string InstalledUtc { get; set; } = "";
        public List<string> ManagedFiles { get; set; } = [];
    }
}
