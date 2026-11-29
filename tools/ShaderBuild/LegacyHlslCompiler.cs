using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace HandPegShaderBuild;

/// <summary>
/// Legacy Shader Model 5.0 DXBC compiler via Windows' <c>d3dcompiler_47.dll</c>.
/// Kept for parity with the original CompileHlsl build step whenever <c>src\Compositor\Native\D3D11.cs</c> is present.
/// </summary>
public static partial class LegacyHlslCompiler
{
    // D3DCOMPILE_ENABLE_STRICTNESS | D3DCOMPILE_OPTIMIZATION_LEVEL3 | D3DCOMPILE_WARNINGS_ARE_ERRORS.
    private const uint CompileFlags = (1u << 11) | (1u << 15) | (1u << 18);

    // D3D_COMPILE_STANDARD_FILE_INCLUDE.
    private static readonly nint StandardInclude = 1;

    /// <summary>Compiles every VS*/PS* entry point in <paramref name="sources"/> to <c>.cso</c> blobs in <paramref name="outputDirectory"/>.</summary>
    public static bool Compile(IReadOnlyList<string> sources, string outputDirectory, ShaderBuildLog log)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentNullException.ThrowIfNull(log);

        Directory.CreateDirectory(outputDirectory);
        foreach (var stale in Directory.GetFiles(outputDirectory, "*.cso"))
            File.Delete(stale);

        var ok = true;
        var compiled = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawSource in sources)
        {
            var path = Path.GetFullPath(rawSource);
            var shader = File.ReadAllText(path);
            var entries = VsPsEntry().Matches(shader).Select(m => m.Groups[1].Value).ToList();
            if (entries.Count == 0)
                log.LogError("HLSL0006", path, "no VS*/PS* entry point in this shader file");

            foreach (var skipped in AnyVsPsEntry().Matches(shader).Select(m => m.Groups[1].Value).Where(name => !entries.Contains(name)))
            {
                log.LogError("HLSL0005", path,
                    $"{skipped} looks like an entry point but returns neither float4 nor VsOut, so it is not compiled");
            }

            foreach (var entry in entries)
            {
                if (compiled.TryGetValue(entry, out var first))
                {
                    log.LogError("HLSL0004", path, $"{entry} is also defined in {first}");
                    continue;
                }

                compiled[entry] = path;
                var profile = entry.StartsWith("VS", StringComparison.Ordinal) ? "vs_5_0" : "ps_5_0";
                var hr = D3DCompileFromFile(path, 0, StandardInclude, entry, profile, CompileFlags, 0, out var code, out var errors);

                if (errors != 0)
                {
                    string text;
                    try
                    {
                        text = Encoding.ASCII.GetString(ReadBlob(errors)).TrimEnd('\0', '\r', '\n');
                    }
                    finally
                    {
                        Marshal.Release(errors);
                    }

                    if (hr < 0)
                        log.LogError("HLSL0001", path, $"{entry} ({profile}): {text}");
                    else if (text.Length > 0)
                        log.LogInfo($"{entry}: {text}", path);
                }

                if (hr < 0)
                {
                    ok = false;
                    if (code != 0)
                        Marshal.Release(code);
                    if (errors == 0)
                    {
                        log.LogError("HLSL0002", path,
                            string.Create(CultureInfo.InvariantCulture, $"{entry} ({profile}) failed: 0x{hr:X8}"));
                    }

                    continue;
                }

                try
                {
                    File.WriteAllBytes(Path.Combine(outputDirectory, entry + ".cso"), ReadBlob(code));
                }
                finally
                {
                    if (code != 0)
                        Marshal.Release(code);
                }
            }
        }

        return ok && !log.HasErrors;
    }

    private static unsafe byte[] ReadBlob(nint blob)
    {
        var vtable = *(nint**)blob;
        var getBufferPointer = (delegate* unmanaged[Stdcall]<nint, nint>)vtable[3];
        var getBufferSize = (delegate* unmanaged[Stdcall]<nint, nuint>)vtable[4];
        var pointer = getBufferPointer(blob);
        var size = checked((int)getBufferSize(blob));
        var bytes = new byte[size];
        if (size > 0)
            Marshal.Copy(pointer, bytes, 0, size);
        return bytes;
    }

    [LibraryImport("d3dcompiler_47.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int D3DCompileFromFile(
        string fileName,
        nint defines,
        nint include,
        [MarshalAs(UnmanagedType.LPStr)] string entry,
        [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1,
        uint flags2,
        out nint code,
        out nint errors);

    [GeneratedRegex(@"^\s*(?:float4|VsOut)\s+((?:VS|PS)\w+)\s*\(", RegexOptions.Multiline)]
    private static partial Regex VsPsEntry();

    [GeneratedRegex(@"^\s*\w+\s+((?:VS|PS)\w+)\s*\(", RegexOptions.Multiline)]
    private static partial Regex AnyVsPsEntry();
}
