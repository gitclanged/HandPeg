using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using HandPegApp.Services;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0A2 (task 7): Direct3D 11 is retired from src. d3d12-60a2-d3d11-retired fails while any D3D11 type or interop reference is left:
/// the legacy backend's interop file (src\Compositor\Native\D3D11.cs), a code token naming a D3D11 API (the D3D11 interop class, an
/// ID3D11* interface or its slots, D3D11CreateDevice, D3D11On12, an MF D3D11 attribute, ID3D10Multithread), a d3d11.dll import, or a
/// legacy SM 5.0 blob still embedded in HandPeg (HandPegApp.Shaders.*.cso, made only while D3D11.cs exists). Strings count; comments
/// do not (they may tell what D3D11 did). Not D3D11 interop: FFmpeg's own "-hwaccel d3d11va" (lowercase, its process) and the
/// GpuRenderBackend.D3D11 label (what a worker from before Pass 6.0A reports).
/// </summary>
public static partial class D3D11Retirement60A2Tests
{
    /// <summary>Fewer C# files than this under src means the scan did not see the tree (561 when the pass began).</summary>
    private const int LeastFiles = 400;

    public static IEnumerable<GraphResult> All()
    {
        yield return Case("d3d12-60a2-d3d11-retired",
            "# Direct3D 11 is retired from src (Pass 6.0A2): Native\\D3D11.cs deleted, no code names a D3D11 type or interop, no legacy SM 5.0 blob embedded.",
            Retired);
    }

    // A D3D11 or D3D10 API name as code or string (case-sensitive: FFmpeg's "d3d11va" is not one), and a d3d11 library import.
    [GeneratedRegex(@"\bI?D3D1[01]\w*")]
    private static partial Regex ApiToken();

    [GeneratedRegex(@"d3d11(?:\.dll)?""", RegexOptions.IgnoreCase)]
    private static partial Regex LibraryName();

    // The backend label: its uses anywhere, and its member inside enum GpuRenderBackend.
    [GeneratedRegex(@"\bGpuRenderBackend\.D3D11\b")]
    private static partial Regex BackendLabel();

    [GeneratedRegex(@"\bD3D11\s*=\s*\d+")]
    private static partial Regex BackendMember();

    [GeneratedRegex(@"\benum\s+GpuRenderBackend\b")]
    private static partial Regex BackendEnum();

    private static void Retired(Action<bool, string> expect)
    {
        var src = Path.Combine(SourceProbe.Root, "src");
        expect(!File.Exists(Path.Combine(src, "Compositor", "Native", "D3D11.cs")), "the legacy backend's interop file is deleted (src\\Compositor\\Native\\D3D11.cs)");

        var files = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories).ToList();
        var found = files.SelectMany(file => References(file).Select(r => F($"{Path.GetRelativePath(SourceProbe.Root, file)}:{r.Line} {r.Token}"))).ToList();
        expect(files.Count >= LeastFiles, F($"every C# file under src was scanned (at least {LeastFiles})"));
        expect(found.Count == 0, "no code under src names a D3D11 type or interop (D3D11*, ID3D11*, ID3D10*, d3d11.dll)"
            + (found.Count == 0 ? "" : F($": {found.Count}, first {string.Join(", ", found.Take(12))}")));

        var blobs = typeof(AppLog).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("HandPegApp.Shaders.", StringComparison.Ordinal) && name.EndsWith(".cso", StringComparison.OrdinalIgnoreCase)).ToList();
        expect(blobs.Count == 0, "HandPeg embeds no legacy SM 5.0 shader blob (HandPegApp.Shaders.*.cso)"
            + (blobs.Count == 0 ? "" : F($": {blobs.Count}, first {string.Join(", ", blobs.Take(6))}")));
    }

    private static string F(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    /// <summary>Each D3D11 API name or d3d11 import in the code of <paramref name="file"/>, by line (the backend label scrubbed first).</summary>
    internal static IEnumerable<(int Line, string Token)> References(string file)
    {
        var inBackendEnum = false;
        foreach (var (line, code) in CodeLines(File.ReadAllText(file)))
        {
            inBackendEnum |= BackendEnum().IsMatch(code);
            var scrubbed = BackendLabel().Replace(code, "");
            if (inBackendEnum)
                scrubbed = BackendMember().Replace(scrubbed, "");
            if (inBackendEnum && code.Contains('}'))
                inBackendEnum = false;
            foreach (Match match in ApiToken().Matches(scrubbed))
                yield return (line, match.Value);
            foreach (Match match in LibraryName().Matches(scrubbed))
                yield return (line, match.Value);
        }
    }

    /// <summary>
    /// The code of C# <paramref name="text"/> line by line with its comments blanked; strings and chars are kept (so a "//" inside a URL
    /// does not hide the rest of its line, and an import's "d3d11.dll" is code). Regular, verbatim and raw strings are skipped whole.
    /// </summary>
    internal static IEnumerable<(int Line, string Code)> CodeLines(string text)
    {
        var code = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i + 1 < text.Length && text[i + 1] != '\n')
                    i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                for (i += 2; i < text.Length && !(text[i] == '*' && i + 1 < text.Length && text[i + 1] == '/'); i++)
                {
                    if (text[i] == '\n')
                        code.Append('\n');
                }

                i++;
                continue;
            }

            if (c == '\'')
            {
                code.Append(c);
                for (i++; i < text.Length && text[i] != '\'' && text[i] != '\n'; i++)
                {
                    code.Append(text[i]);
                    if (text[i] == '\\' && i + 1 < text.Length)
                        code.Append(text[++i]);
                }

                if (i < text.Length)
                    code.Append(text[i]);
                continue;
            }

            if (c == '"')
            {
                i = SkipString(text, i, code);
                continue;
            }

            code.Append(c);
        }

        var lines = code.ToString().Split('\n');
        for (var n = 0; n < lines.Length; n++)
        {
            if (lines[n].Trim().Length > 0)
                yield return (n + 1, lines[n]);
        }
    }

    // Copies the string literal opening at text[start] (a quote) into code; returns the index of its last character. A verbatim string
    // (@"..." or @$"...") may open with an escaped quote, so only a non-verbatim run of three or more quotes opens a raw string.
    private static int SkipString(string text, int start, StringBuilder code)
    {
        var verbatim = start > 0 && (text[start - 1] == '@' || (start > 1 && text[start - 1] == '$' && text[start - 2] == '@'));
        if (!verbatim)
        {
            var quotes = 0;
            while (start + quotes < text.Length && text[start + quotes] == '"')
                quotes++;
            if (quotes >= 3)
            {
                // Raw string: up to the next run of as many quotes.
                var close = text.IndexOf(new string('"', quotes), start + quotes, StringComparison.Ordinal);
                var end = close < 0 ? text.Length - 1 : close + quotes - 1;
                code.Append(text, start, end - start + 1);
                return end;
            }

            if (quotes == 2)
            {
                code.Append("\"\"");
                return start + 1;
            }
        }

        code.Append('"');
        for (var i = start + 1; i < text.Length; i++)
        {
            code.Append(text[i]);
            if (verbatim && text[i] == '"' && i + 1 < text.Length && text[i + 1] == '"')
            {
                code.Append(text[++i]);
                continue;
            }

            if (!verbatim && text[i] == '\\' && i + 1 < text.Length)
            {
                code.Append(text[++i]);
                continue;
            }

            if (text[i] == '"' || (!verbatim && text[i] == '\n'))
                return i;
        }

        return text.Length - 1;
    }
}
