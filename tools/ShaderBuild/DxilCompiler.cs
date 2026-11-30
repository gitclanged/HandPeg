using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace HandPegShaderBuild;

/// <summary>
/// Compiles every .hlsl file under src\Compositor with DXC to Shader Model 6.x DXIL (default 6.6, overridable via
/// <c>// hp:model 6.x</c> and <c>// hp:hlsl 20xx</c>). Compiles with <c>-enable-16bit-types</c> first, and automatically emits
/// <c>&lt;name&gt;.fp32.dxil</c> without 16-bit types whenever the container's SFI0 flags report native 16-bit operations.
/// </summary>
public static partial class DxilCompiler
{
    private sealed record CompileJob(string Path, string Name, string? Entry, string Profile, string Language);

    private sealed record QueuedDiagnostic(bool IsError, string Code, string Path, string Text);

    /// <summary>Discovers entry points/libraries in <paramref name="sources"/> and compiles them into <paramref name="outputDirectory"/>.</summary>
    public static bool Compile(
        IReadOnlyList<string> sources,
        string outputDirectory,
        string compiler,
        IReadOnlyList<string> includeDirectories,
        ShaderBuildLog log)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(compiler);
        ArgumentNullException.ThrowIfNull(includeDirectories);
        ArgumentNullException.ThrowIfNull(log);

        if (!File.Exists(compiler))
        {
            log.LogError("HLSL0009", null, $"DXC is not in the NuGet cache ({compiler}): restore the project (dotnet restore HandPegApp.csproj).");
            return false;
        }

        Directory.CreateDirectory(outputDirectory);
        foreach (var stale in Directory.GetFiles(outputDirectory, "*.dxil"))
            File.Delete(stale);

        var jobs = new List<CompileJob>();
        var named = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawSource in sources)
        {
            var path = Path.GetFullPath(rawSource);
            var text = File.ReadAllText(path);
            var modelMatch = ModelDirective().Match(text);
            var shaderModel = "6_" + (modelMatch.Success ? modelMatch.Groups[1].Value : "6");
            var languageMatch = LanguageDirective().Match(text);
            var hlslVersion = languageMatch.Success ? languageMatch.Groups[1].Value : "2018";

            var entries = VsPsEntry().Matches(text).Select(m => m.Groups[1].Value).ToList();
            var computes = CsEntry().Matches(text).Select(m => m.Groups[1].Value).ToList();
            var isLibrary = ShaderLibraryAttr().IsMatch(text);

            foreach (var skipped in AnyVsPsEntry().Matches(text).Select(m => m.Groups[1].Value).Where(n => !entries.Contains(n)))
            {
                log.LogError("HLSL0005", path,
                    $"{skipped} looks like an entry point but returns neither float4 nor VsOut, so it is not compiled");
            }

            foreach (var skipped in AnyCsEntry().Matches(text).Select(m => m.Groups[1].Value).Where(n => !computes.Contains(n)))
            {
                log.LogError("HLSL0005", path,
                    $"{skipped} looks like a compute entry point but is not void, so it is not compiled");
            }

            if (entries.Count == 0 && computes.Count == 0 && !isLibrary)
            {
                log.LogError("HLSL0006", path,
                    "no VS*/PS*/CS* entry point and no [shader(...)] library function in this shader file");
            }

            var fileJobs = entries.Concat(computes)
                .Select(entry => new CompileJob(
                    path,
                    entry,
                    entry,
                    (entry.StartsWith("VS", StringComparison.Ordinal)
                        ? "vs_"
                        : entry.StartsWith("PS", StringComparison.Ordinal) ? "ps_" : "cs_") + shaderModel,
                    hlslVersion))
                .ToList();

            if (isLibrary)
            {
                fileJobs.Add(new CompileJob(
                    path,
                    "Lib" + Path.GetFileNameWithoutExtension(path),
                    null,
                    "lib_" + shaderModel,
                    hlslVersion));
            }

            foreach (var job in fileJobs)
            {
                if (named.TryGetValue(job.Name, out var first))
                {
                    log.LogError("HLSL0004", path, $"{job.Name} is also defined in {first}");
                    continue;
                }

                named[job.Name] = path;
                jobs.Add(job);
            }
        }

        if (log.HasErrors)
            return false;

        var messages = new ConcurrentQueue<QueuedDiagnostic>();
        Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount) }, job =>
        {
            var output = Path.Combine(outputDirectory, job.Name + ".dxil");
            if (RunDxc(compiler, job, native16: true, output, includeDirectories, out var text) != 0)
            {
                messages.Enqueue(new QueuedDiagnostic(true, "HLSL0001", job.Path, $"{job.Name} ({job.Profile}): {text}"));
                return;
            }

            if (text.Length > 0)
                messages.Enqueue(new QueuedDiagnostic(false, "", job.Path, $"{job.Name}: {text}"));

            if (DxilContainer.UsesNative16BitOps(output))
            {
                var fp32Output = Path.Combine(outputDirectory, job.Name + ".fp32.dxil");
                if (RunDxc(compiler, job, native16: false, fp32Output, includeDirectories, out var fp32Text) != 0)
                {
                    messages.Enqueue(new QueuedDiagnostic(true, "HLSL0008", job.Path,
                        $"{job.Name} uses native 16-bit types and does not compile without them (write half, not float16_t, so its FP32 variant builds): {fp32Text}"));
                }
            }
        });

        foreach (var message in messages
            .OrderBy(m => m.Path, StringComparer.Ordinal)
            .ThenBy(m => m.Code, StringComparer.Ordinal)
            .ThenBy(m => m.Text, StringComparer.Ordinal))
        {
            if (message.IsError)
                log.LogError(message.Code, message.Path, message.Text);
            else
                log.LogInfo(message.Text, message.Path);
        }

        var blobCount = Directory.GetFiles(outputDirectory, "*.dxil").Length;
        log.LogInfo(string.Create(CultureInfo.InvariantCulture, $"DXC: {blobCount} shader blobs in {outputDirectory}"));
        return !log.HasErrors;
    }

    private static int RunDxc(
        string compiler,
        CompileJob job,
        bool native16,
        string output,
        IReadOnlyList<string> includeDirectories,
        out string text)
    {
        var start = new ProcessStartInfo(compiler)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        start.ArgumentList.Add("-nologo");
        start.ArgumentList.Add("-T");
        start.ArgumentList.Add(job.Profile);
        start.ArgumentList.Add("-HV");
        start.ArgumentList.Add(job.Language);
        start.ArgumentList.Add("-O3");
        start.ArgumentList.Add("-WX");
        start.ArgumentList.Add("-Qstrip_reflect");
        start.ArgumentList.Add("-Qstrip_debug");

        if (job.Entry is not null)
        {
            start.ArgumentList.Add("-E");
            start.ArgumentList.Add(job.Entry);
        }

        if (native16)
            start.ArgumentList.Add("-enable-16bit-types");

        foreach (var folder in includeDirectories)
        {
            var trimmed = folder.Trim().TrimEnd('\\');
            if (trimmed.Length > 0)
            {
                start.ArgumentList.Add("-I");
                start.ArgumentList.Add(trimmed);
            }
        }

        start.ArgumentList.Add("-Fo");
        start.ArgumentList.Add(output);
        start.ArgumentList.Add(job.Path);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"Failed to start DXC compiler: {compiler}");
        var errorsTask = process.StandardError.ReadToEndAsync();
        var written = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        text = (written + errorsTask.GetAwaiter().GetResult()).Trim();
        return process.ExitCode;
    }

    [GeneratedRegex(@"^\s*(?:float4|VsOut)\s+((?:VS|PS)\w+)\s*\(", RegexOptions.Multiline)]
    private static partial Regex VsPsEntry();

    [GeneratedRegex(@"^\s*\w+\s+((?:VS|PS)\w+)\s*\(", RegexOptions.Multiline)]
    private static partial Regex AnyVsPsEntry();

    [GeneratedRegex(@"^\s*void\s+(CS\w+)\s*\(", RegexOptions.Multiline)]
    private static partial Regex CsEntry();

    [GeneratedRegex(@"^\s*\w+\s+(CS\w+)\s*\(", RegexOptions.Multiline)]
    private static partial Regex AnyCsEntry();

    [GeneratedRegex(@"\[\s*shader\s*\(\s*""")]
    private static partial Regex ShaderLibraryAttr();

    [GeneratedRegex(@"^\s*//\s*hp:model\s+6\.(\d+)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex ModelDirective();

    [GeneratedRegex(@"^\s*//\s*hp:hlsl\s+(20\d\d)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex LanguageDirective();
}
