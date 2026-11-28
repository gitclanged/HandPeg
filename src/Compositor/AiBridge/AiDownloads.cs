using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using HandPegApp.Compositor.Dx12;
using HandPegApp.Services;

namespace HandPegApp.Compositor.AiBridge;

/// <summary>
/// The optional first-use download of the AI runtime (deps\onnxruntime) and models (deps\models), the DependencyUpdater way: every file
/// pinned (https, SHA-256, size: AiModelFile.Pinned), each source downloaded once into deps\.staging, archive entries extracted there,
/// every file checked against its own pin, and only when all of them check out moved into place (same volume, so a half-written file
/// never sits where the worker loads from). Files already there, downloaded before or dropped in by the user, are used as they are:
/// never overwritten and never downloaded again; nothing is fetched when every file is present.
/// </summary>
internal static class AiDownloads
{
    private static string StagingRoot => Path.Combine(AppPaths.Deps, ".staging");

    /// <summary>The files of <paramref name="files"/> not yet in <paramref name="folder"/> (what an install would download).</summary>
    public static IReadOnlyList<AiModelFile> Missing(IReadOnlyList<AiModelFile> files, string folder) => [.. files.Where(f => !AiModels.Present(folder, f))];

    /// <summary>Downloads the model's missing files into <see cref="AiModels.Folder"/>; returns how many were installed (0: all there).</summary>
    public static Task<int> InstallModelAsync(AiModelId id, IProgress<InstallProgress>? progress, CancellationToken cancel) =>
        InstallAsync(AiModels.Of(id).Files, AiModels.Folder, AiModels.Of(id).Label, progress, cancel);

    /// <summary>Downloads this RID's missing runtime files into <see cref="AiModels.RuntimeFolder"/>; returns how many were installed.</summary>
    public static Task<int> InstallRuntimeAsync(IProgress<InstallProgress>? progress, CancellationToken cancel) =>
        InstallAsync(AiModels.RuntimeFiles(DependencyUpdater.IsArm64), AiModels.RuntimeFolder, "ONNX Runtime", progress, cancel);

    // ----- First use (Smart Lasso, Studio Voice, NPU captions, RIFE) -----
    // One install per model per process at a time (callers meanwhile share it), always on the thread pool (never the UI, render or mixer
    // thread), never before Frame 1 in the editor and never with AI off. A failed install is tried again only after RetryAfterMs.

    /// <summary>How long a failed first-use install waits before the next first use tries it again.</summary>
    public const long RetryAfterMs = 5 * 60_000;

    private static readonly Lock FirstUseGate = new();
    private static readonly Dictionary<AiModelId, Task<bool>> FirstUse = [];
    private static readonly Dictionary<AiModelId, long> FailedAt = [];
    private static Task<int>? _runtime;

    /// <summary>
    /// First use of <paramref name="id"/>: installs whatever of ONNX Runtime and the model is missing (see the section above); true when
    /// both are there, false when they could not be installed (logged) or may not be yet (before Frame 1, AI off, a recent failure).
    /// Never throws. <paramref name="progress"/> follows the install this call started (one already running reports to its own).
    /// </summary>
    public static Task<bool> EnsureAsync(AiModelId id, IProgress<InstallProgress>? progress = null)
    {
        if (!AppSettings.Current.AiWorkerEnabled || GpuProcess.IsEditor && !StartupTrace.FirstFrameDrawn)
            return Task.FromResult(false);
        lock (FirstUseGate)
        {
            if (FirstUse.TryGetValue(id, out var running))
                return running;
            if (FailedAt.TryGetValue(id, out var failed) && Environment.TickCount64 - failed < RetryAfterMs)
                return Task.FromResult(false);
            var install = Task.Run(() => InstallForFirstUseAsync(id, progress));
            FirstUse[id] = install;
            _ = install.ContinueWith(done =>
            {
                lock (FirstUseGate)
                {
                    if (FirstUse.TryGetValue(id, out var current) && current == done)
                        FirstUse.Remove(id);
                    if (done is { IsCompletedSuccessfully: true, Result: true })
                        FailedAt.Remove(id);
                    else
                        FailedAt[id] = Environment.TickCount64;
                }
            }, TaskScheduler.Default);
            return install;
        }
    }

    /// <summary>
    /// Runs <paramref name="job"/> on <paramref name="host"/>; when it answers ModelMissing (first use), installs <paramref name="model"/>
    /// and ONNX Runtime (<see cref="EnsureAsync"/>) and, once both are there, runs it once more.
    /// </summary>
    public static async Task<AiJobResult> RunInstallingAsync(AiWorkerHost host, AiModelId model, AiJobRequest job, TimeSpan within)
    {
        var answer = await host.RunAsync(job, within).ConfigureAwait(false);
        return answer.Status == AiJobStatus.ModelMissing && await EnsureAsync(model).ConfigureAwait(false)
            ? await host.RunAsync(job, within).ConfigureAwait(false)
            : answer;
    }

    // The runtime (shared by every model, one install at a time), then the model; false with the reason logged.
    private static async Task<bool> InstallForFirstUseAsync(AiModelId id, IProgress<InstallProgress>? progress)
    {
        try
        {
            Task<int> runtime;
            lock (FirstUseGate)
                runtime = _runtime is { IsCompleted: false } busy ? busy : _runtime = Task.Run(() => InstallRuntimeAsync(progress, CancellationToken.None));
            await runtime.ConfigureAwait(false);
            await InstallModelAsync(id, progress, CancellationToken.None).ConfigureAwait(false);
            return AiModels.Installed(id) && Missing(AiModels.RuntimeFiles(DependencyUpdater.IsArm64), AiModels.RuntimeFolder).Count == 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write($"AI: {AiModels.Of(id).Label} could not be installed on first use", ex);
            return false;
        }
    }

    /// <summary>Stages, verifies and swaps in the missing files of <paramref name="files"/> (see the class summary). Throws on any mismatch.</summary>
    public static async Task<int> InstallAsync(IReadOnlyList<AiModelFile> files, string folder, string label, IProgress<InstallProgress>? progress, CancellationToken cancel)
    {
        var missing = Missing(files, folder);
        if (missing.Count == 0)
            return 0;
        if (missing.FirstOrDefault(f => !f.Pinned) is { } unpinned)
            throw new InvalidDataException($"No checksum is known for {unpinned.Name}, so {label} was not installed.");

        var report = progress ?? new Progress<InstallProgress>();
        var staging = Path.Combine(StagingRoot, "ai_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(staging);
            var source = 0;
            foreach (var group in missing.GroupBy(f => f.Url!, StringComparer.Ordinal))
            {
                var download = Path.Combine(staging, "source" + source++ + ".download");
                var archiveHash = await DependencyUpdater.DownloadAsync(group.Key, download, label, report, cancel).ConfigureAwait(false);
                foreach (var file in group)
                {
                    var staged = Path.Combine(staging, file.Name);
                    var (hash, bytes) = file.Entry is null ? (archiveHash, new FileInfo(download).Length) : Extract(download, group.Key, file.Entry, staged, cancel);
                    if (file.Entry is null)
                        File.Copy(download, staged, overwrite: true);
                    if (bytes != file.Bytes)
                        throw new InvalidDataException($"The download of {file.Name} is {bytes} bytes, not {file.Bytes}, and was thrown away.");
                    DependencyUpdater.Verify(file.Name, hash, file.Sha256);
                }

                File.Delete(download);
            }

            // Every file checked out: move them in, never over a file. One a user or another process's install placed meanwhile stays as
            // it is; only a confirmed 0-byte leftover is removed first.
            Directory.CreateDirectory(folder);
            var installed = 0;
            foreach (var file in missing)
            {
                if (AiModels.Present(folder, file))
                    continue;
                var destination = Path.Combine(folder, file.Name);
                try
                {
                    if (new FileInfo(destination) is { Exists: true, Length: 0 })
                        File.Delete(destination);
                    File.Move(Path.Combine(staging, file.Name), destination, overwrite: false);
                    installed++;
                }
                catch (IOException) when (AiModels.Present(folder, file))
                {
                    // Placed meanwhile: theirs, and there all the same.
                }
            }

            AppLog.Write($"Installed {label}: {installed} file(s), SHA-256 verified.");
            return installed;
        }
        finally
        {
            DeleteStaging(staging);
        }
    }

    // Copies one entry of a zip (NuGet package) or .tar.gz out to destination, hashing it on the way; its SHA-256 and length.
    private static (string Hash, long Bytes) Extract(string archive, string url, string entry, string destination, CancellationToken cancel)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long bytes = 0;
        void Copy(Stream from)
        {
            using var to = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            int read;
            while ((read = from.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancel.ThrowIfCancellationRequested();
                to.Write(buffer, 0, read);
                sha.AppendData(buffer, 0, read);
                bytes += read;
            }
        }

        if (url.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            using var file = File.OpenRead(archive);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var tar = new TarReader(gzip);
            while (tar.GetNextEntry() is { } item)
            {
                if (item.DataStream is { } data && item.Name.TrimStart('.', '/') == entry)
                {
                    Copy(data);
                    return (Convert.ToHexString(sha.GetHashAndReset()), bytes);
                }
            }
        }
        else
        {
            using var zip = ZipFile.OpenRead(archive);
            if (zip.GetEntry(entry) is { } item)
            {
                using (var data = item.Open())
                    Copy(data);
                return (Convert.ToHexString(sha.GetHashAndReset()), bytes);
            }
        }

        throw new InvalidDataException($"The download has no {entry}, so it was not installed.");
    }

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
}
