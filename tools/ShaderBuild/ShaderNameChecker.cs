using System.IO;
using System.Text.RegularExpressions;

namespace HandPegShaderBuild;

/// <summary>
/// HLSL0007 build gate: verifies every <c>"VS*"</c>, <c>"PS*"</c>, <c>"CS*"</c>, or <c>"Lib*"</c> string literal
/// in C# sources names a compiled DXIL entry point or library blob in <c>obj\dxil\</c>.
/// </summary>
public static partial class ShaderNameChecker
{
    /// <summary>Checks every C# file in <paramref name="sources"/> against compiled <c>*.dxil</c> blobs in <paramref name="shaderDirectory"/>.</summary>
    public static bool Check(IReadOnlyList<string> sources, string shaderDirectory, ShaderBuildLog log)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentException.ThrowIfNullOrWhiteSpace(shaderDirectory);
        ArgumentNullException.ThrowIfNull(log);

        var compiled = new HashSet<string>(
            Directory.GetFiles(shaderDirectory, "*.dxil")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(static name => !string.IsNullOrEmpty(name))
                .Select(static name => name!.EndsWith(".fp32", StringComparison.Ordinal) ? name[..^5] : name),
            StringComparer.Ordinal);

        foreach (var rawSource in sources)
        {
            var path = Path.GetFullPath(rawSource);
            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (Match match in ShaderLiteral().Matches(lines[i]))
                {
                    var name = match.Groups[1].Value;
                    if (!compiled.Contains(name))
                    {
                        log.LogError("HLSL0007", path, $"\"{name}\" names no compiled shader entry point",
                            line: i + 1, column: match.Index + 1);
                    }
                }
            }
        }

        return !log.HasErrors;
    }

    [GeneratedRegex("\"((?:VS|PS|CS|Lib)[A-Z]\\w*)\"")]
    private static partial Regex ShaderLiteral();
}
