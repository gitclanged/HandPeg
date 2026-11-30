using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using HandPegShaderBuild;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.1.2A: verifies the standalone Roslyn-compiled <c>tools\ShaderBuild</c> project (SM 6.6+ DXIL compilation,
/// automatic SFI0 <c>.fp32.dxil</c> fallback generation, HLSL0004..0009 enforcement, HLSL0007 missing-entry-point build
/// failure, and removal of inline <c>RoslynCodeTaskFactory</c> XML from <c>HandPegApp.csproj</c>) and
/// <c>tools\Release.ps1</c>'s clean 4+4 GitHub release asset-manifest contract plus strict ASCII-only <c>.ps1</c> hygiene.
/// </summary>
public static class ShaderBuildAndRelease612Tests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return Case("shader-build-612-extract",
            "# Standalone tools\\ShaderBuild: HandPegApp.csproj inline XML removed, DXC SM 6.6+ compile, SFI0 .fp32.dxil fallback, HLSL0004..0009.",
            ShaderBuildExtract);
        yield return Case("shader-build-612-hlsl0007",
            "# Standalone tools\\ShaderBuild HLSL0007: detects missing VS/PS/CS/Lib entry-point literals in-process and via CLI canonical MSBuild output.",
            ShaderBuildHlsl0007);
        yield return Case("release-612-asset-manifest",
            "# tools\\Release.ps1 clean 4+4 GitHub release asset manifest (--noPortable, uniform Setup names, RELEASES removal) and ASCII-only .ps1 hygiene.",
            ReleaseAssetManifest);
    }

    private static void ShaderBuildExtract(Action<bool, string> expect)
    {
        var root = SourceProbe.Root;
        var appCsproj = File.ReadAllText(Path.Combine(root, "HandPegApp.csproj"));
        expect(!appCsproj.Contains("RoslynCodeTaskFactory", StringComparison.Ordinal)
               && !appCsproj.Contains("<![CDATA[", StringComparison.Ordinal),
            "HandPegApp.csproj contains no inline RoslynCodeTaskFactory or CDATA shader C# tasks");

        expect(appCsproj.Contains(@"tools\ShaderBuild\HandPegShaderBuild.csproj", StringComparison.Ordinal)
               && appCsproj.Contains("Name=\"BuildShaderTool\"", StringComparison.Ordinal)
               && appCsproj.Contains("Name=\"CompileShaders\"", StringComparison.Ordinal)
               && appCsproj.Contains("Name=\"CompileDxil\"", StringComparison.Ordinal)
               && appCsproj.Contains("Name=\"EmbedShaders\"", StringComparison.Ordinal)
               && appCsproj.Contains("Name=\"CheckShaderNames\"", StringComparison.Ordinal)
               && appCsproj.Contains("Outputs=\"$(DxilOutput)dxil.stamp\"", StringComparison.Ordinal)
               && appCsproj.Contains("Outputs=\"$(DxilOutput)names.stamp\"", StringComparison.Ordinal),
            "HandPegApp.csproj wires BuildShaderTool, CompileShaders, CompileDxil, EmbedShaders, and CheckShaderNames with incremental stamps");

        var toolCsprojPath = Path.Combine(root, "tools", "ShaderBuild", "HandPegShaderBuild.csproj");
        var toolCsproj = File.Exists(toolCsprojPath) ? File.ReadAllText(toolCsprojPath) : "";
        var toolDll = Path.Combine(root, "tools", "ShaderBuild", "bin", "Release", "net10.0", "HandPeg.ShaderBuild.dll");
        expect(toolCsproj.Contains(@"build\HandPeg.Common.props", StringComparison.Ordinal)
               && toolCsproj.Contains("<PlatformTarget>AnyCPU</PlatformTarget>", StringComparison.Ordinal)
               && toolCsproj.Contains("<UseAppHost>false</UseAppHost>", StringComparison.Ordinal)
               && File.Exists(toolDll),
            "tools\\ShaderBuild\\HandPegShaderBuild.csproj imports HandPeg.Common.props as an AnyCPU host tool and builds HandPeg.ShaderBuild.dll");

        // Synthetic SFI0 container parser checks (truncated, non-DXBC, clear bit, set bit 0x40000).
        expect(!DxilContainer.UsesNative16BitOps([])
               && !DxilContainer.UsesNative16BitOps(new byte[48])
               && !DxilContainer.UsesNative16BitOps(MakeFakeDxbcWithSfi0(0UL))
               && DxilContainer.UsesNative16BitOps(MakeFakeDxbcWithSfi0(DxilContainer.NativeLowPrecisionFlag)),
            "DxilContainer.UsesNative16BitOps parses DXBC SFI0 flag 0x40000 safely on valid and malformed inputs");

        // Embedded HandPeg.dll resources produced by the extracted tool include both primary DXIL and .fp32.dxil fallbacks.
        var embedded = typeof(HandPegApp.Compositor.CompositorWorker).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("HandPegApp.Dxil.", StringComparison.Ordinal) && n.EndsWith(".dxil", StringComparison.Ordinal))
            .ToList();
        var embeddedFp32 = embedded.Where(n => n.EndsWith(".fp32.dxil", StringComparison.Ordinal)).ToList();
        expect(embedded.Count >= 90 && embeddedFp32.Count >= 4,
            "HandPeg.dll embeds compiled DXIL shaders and automatic .fp32.dxil fallbacks produced by tools\\ShaderBuild");

        var dxc = ResolveDxcPath(root);
        expect(File.Exists(dxc), "DXC compiler exists in the local NuGet cache");
        if (!File.Exists(dxc))
            return;

        var temp = Path.Combine(Path.GetTempPath(), "HandPeg.ShaderBuildTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var srcDir = Path.Combine(temp, "hlsl");
            var outDir = Path.Combine(temp, "dxil");
            Directory.CreateDirectory(srcDir);

            // 1. Happy path: standard FP32 VS/PS, native 16-bit half PS (triggers .fp32.dxil), and SM 6.6 / HLSL 2021 compute shader.
            var standardFile = Path.Combine(srcDir, "Standard.hlsl");
            File.WriteAllText(standardFile, """
                float4 VSTest(uint id : SV_VertexID) : SV_Position
                {
                    return float4(id == 1 ? 3.0 : -1.0, id == 2 ? 3.0 : -1.0, 0.0, 1.0);
                }

                float4 PSTest(float4 pos : SV_Position) : SV_Target
                {
                    return float4(pos.xy * 0.001, 0.5, 1.0);
                }
                """);

            var halfFile = Path.Combine(srcDir, "HalfOps.hlsl");
            File.WriteAllText(halfFile, """
                float4 PSHalfFallback(float4 pos : SV_Position) : SV_Target
                {
                    half4 c = half4(pos);
                    half4 scaled = c * half(0.5h) + half(0.25h);
                    return float4(scaled);
                }
                """);

            var computeFile = Path.Combine(srcDir, "Compute.hlsl");
            File.WriteAllText(computeFile, """
                // hp:model 6.6
                // hp:hlsl 2021
                RWTexture2D<float4> OutTex : register(u0);

                [numthreads(8, 8, 1)]
                void CSFill(uint3 tid : SV_DispatchThreadID)
                {
                    OutTex[tid.xy] = float4(1.0, 0.0, 0.5, 1.0);
                }
                """);

            var okLog = new ShaderBuildLog();
            var compiled = DxilCompiler.Compile([standardFile, halfFile, computeFile], outDir, dxc, [], okLog);
            var vsPath = Path.Combine(outDir, "VSTest.dxil");
            var psPath = Path.Combine(outDir, "PSTest.dxil");
            var halfPath = Path.Combine(outDir, "PSHalfFallback.dxil");
            var fp32Path = Path.Combine(outDir, "PSHalfFallback.fp32.dxil");
            var csPath = Path.Combine(outDir, "CSFill.dxil");
            expect(compiled && !okLog.HasErrors
                   && File.Exists(vsPath) && File.Exists(psPath) && File.Exists(csPath)
                   && !File.Exists(Path.Combine(outDir, "PSTest.fp32.dxil")),
                "DxilCompiler compiles SM 6.6 VS/PS/CS shaders with hp:model and hp:hlsl directives and skips .fp32.dxil for FP32-only entries");

            expect(File.Exists(halfPath) && File.Exists(fp32Path)
                   && DxilContainer.UsesNative16BitOps(halfPath)
                   && !DxilContainer.UsesNative16BitOps(fp32Path),
                "DxilCompiler detects SFI0 native 16-bit ops and automatically compiles an FP32-only .fp32.dxil fallback");

            // 2. HLSL0004 (duplicate), HLSL0005 (bad return type), HLSL0006 (no entry point).
            var dupFile = Path.Combine(srcDir, "Duplicate.hlsl");
            File.WriteAllText(dupFile, "float4 PSTest(float4 p : SV_Position) : SV_Target { return p; }\n");
            var badRetFile = Path.Combine(srcDir, "BadReturn.hlsl");
            File.WriteAllText(badRetFile, """
                float3 PSWrongReturn(float4 p : SV_Position) : SV_Target { return p.xyz; }
                int CSWrongReturn(uint3 id : SV_DispatchThreadID) { return (int)id.x; }
                """);
            var emptyFile = Path.Combine(srcDir, "Empty.hlsl");
            File.WriteAllText(emptyFile, "static const float kOne = 1.0;\n");

            var errLog = new ShaderBuildLog();
            var errOk = DxilCompiler.Compile([standardFile, dupFile, badRetFile, emptyFile], Path.Combine(temp, "dxil-err"), dxc, [], errLog);
            var codes = errLog.Diagnostics.Where(d => d.Severity == ShaderDiagnosticSeverity.Error).Select(d => d.Code).ToHashSet(StringComparer.Ordinal);
            expect(!errOk && codes.Contains("HLSL0004") && codes.Contains("HLSL0005") && codes.Contains("HLSL0006"),
                "DxilCompiler enforces HLSL0004 (duplicate entry), HLSL0005 (unrecognized return type), and HLSL0006 (no entry point)");

            // 3. HLSL0008 (float16_t compiles with -enable-16bit-types, fails without it).
            var f16File = Path.Combine(srcDir, "ExplicitFloat16.hlsl");
            File.WriteAllText(f16File, """
                float4 PSFloat16Only(float4 pos : SV_Position) : SV_Target
                {
                    float16_t4 v = float16_t4(pos);
                    return float4(v * float16_t(0.5h));
                }
                """);
            var f16Log = new ShaderBuildLog();
            var f16Ok = DxilCompiler.Compile([f16File], Path.Combine(temp, "dxil-f16"), dxc, [], f16Log);
            expect(!f16Ok && f16Log.Diagnostics.Any(d => d.Severity == ShaderDiagnosticSeverity.Error && d.Code == "HLSL0008"),
                "DxilCompiler reports HLSL0008 when a shader uses float16_t and cannot compile its FP32 fallback");

            // 4. HLSL0009 (missing DXC binary).
            var missingDxcLog = new ShaderBuildLog();
            var missingDxcOk = DxilCompiler.Compile([standardFile], Path.Combine(temp, "dxil-nodxc"), Path.Combine(temp, "missing-dxc.exe"), [], missingDxcLog);
            expect(!missingDxcOk && missingDxcLog.Diagnostics.Any(d => d.Severity == ShaderDiagnosticSeverity.Error && d.Code == "HLSL0009"),
                "DxilCompiler reports HLSL0009 when the DXC executable path does not exist");
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    private static void ShaderBuildHlsl0007(Action<bool, string> expect)
    {
        var root = SourceProbe.Root;
        var toolDll = Path.Combine(root, "tools", "ShaderBuild", "bin", "Release", "net10.0", "HandPeg.ShaderBuild.dll");
        var temp = Path.Combine(Path.GetTempPath(), "HandPeg.ShaderNamesTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var dxilDir = Path.Combine(temp, "dxil");
            Directory.CreateDirectory(dxilDir);
            File.WriteAllBytes(Path.Combine(dxilDir, "VSQuad.dxil"), [1]);
            File.WriteAllBytes(Path.Combine(dxilDir, "PSBlend.dxil"), [1]);
            File.WriteAllBytes(Path.Combine(dxilDir, "PSBlend.fp32.dxil"), [1]);
            File.WriteAllBytes(Path.Combine(dxilDir, "CSBlur.dxil"), [1]);
            File.WriteAllBytes(Path.Combine(dxilDir, "LibDxr.dxil"), [1]);

            var validCs = Path.Combine(temp, "Valid.cs");
            File.WriteAllText(validCs, """
                class Ok
                {
                    string[] Names = ["VSQuad", "PSBlend", "CSBlur", "LibDxr", "ps_6_6", "vs", "lib", "Play"];
                }
                """);

            var validLog = new ShaderBuildLog();
            var validOk = ShaderNameChecker.Check([validCs], dxilDir, validLog);
            expect(validOk && !validLog.HasErrors,
                "ShaderNameChecker accepts compiled VS/PS/CS/Lib names (stripping .fp32 suffix) and ignores non-shader literals");

            var brokenCs = Path.Combine(temp, "Broken.cs");
            File.WriteAllText(brokenCs,
                "class Broken\r\n{\r\n    const string A = \"VSMissing\";\r\n    const string B = \"PSMissing\";\r\n    const string C = \"CSMissing\";\r\n    const string D = \"LibMissing\";\r\n}\r\n");

            var brokenLog = new ShaderBuildLog();
            var brokenOk = ShaderNameChecker.Check([brokenCs], dxilDir, brokenLog);
            var errors = brokenLog.Diagnostics.Where(d => d.Severity == ShaderDiagnosticSeverity.Error).ToList();
            expect(!brokenOk
                   && errors.Count == 4
                   && errors.All(e => e.Code == "HLSL0007" && string.Equals(e.FilePath, brokenCs, StringComparison.OrdinalIgnoreCase))
                   && errors[0].Line == 3 && errors[0].Column == 22 && errors[0].Message.Contains("\"VSMissing\"", StringComparison.Ordinal)
                   && errors[1].Line == 4 && errors[1].Message.Contains("\"PSMissing\"", StringComparison.Ordinal)
                   && errors[2].Line == 5 && errors[2].Message.Contains("\"CSMissing\"", StringComparison.Ordinal)
                   && errors[3].Line == 6 && errors[3].Message.Contains("\"LibMissing\"", StringComparison.Ordinal),
                "ShaderNameChecker reports HLSL0007 with exact file, 1-based line, and 1-based column for every missing VS/PS/CS/Lib literal");

            // End-to-end CLI check via `dotnet exec HandPeg.ShaderBuild.dll check-names --sources-file ... --shader-dir ...`.
            var okList = Path.Combine(temp, "ok-sources.txt");
            File.WriteAllText(okList, validCs + "\r\n");
            var (okExit, _, okErr) = RunProcess("dotnet", ["exec", toolDll, "check-names", "--sources-file", okList, "--shader-dir", dxilDir]);
            expect(okExit == 0 && okErr.Length == 0,
                "HandPeg.ShaderBuild CLI check-names exits 0 with empty stderr when every shader literal is compiled");

            var badList = Path.Combine(temp, "bad-sources.txt");
            File.WriteAllText(badList, brokenCs + "\r\n");
            var (badExit, _, badErr) = RunProcess("dotnet", ["exec", toolDll, "check-names", "--sources-file", badList, "--shader-dir", dxilDir]);
            expect(badExit == 1
                   && badErr.Contains($"{brokenCs}(3,22): error HLSL0007: \"VSMissing\" names no compiled shader entry point", StringComparison.Ordinal)
                   && badErr.Contains($"{brokenCs}(4,22): error HLSL0007: \"PSMissing\" names no compiled shader entry point", StringComparison.Ordinal),
                "HandPeg.ShaderBuild CLI check-names exits 1 and emits canonical MSBuild error HLSL0007 lines");
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    private static void ReleaseAssetManifest(Action<bool, string> expect)
    {
        var root = SourceProbe.Root;
        var toolsDir = Path.Combine(root, "tools");
        var releaseScript = Path.Combine(toolsDir, "Release.ps1");

        // 1. ASCII-only & consistent line endings across every tools\*.ps1 script.
        var ps1Files = Directory.GetFiles(toolsDir, "*.ps1", SearchOption.TopDirectoryOnly)
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var nonAsciiFiles = new List<string>();
        var mixedEolFiles = new List<string>();
        foreach (var file in ps1Files)
        {
            var bytes = File.ReadAllBytes(file);
            if (bytes.Any(static b => b > 127))
                nonAsciiFiles.Add(Path.GetFileName(file));
            var text = Encoding.ASCII.GetString(bytes);
            var hasCrlf = text.Contains("\r\n", StringComparison.Ordinal);
            var hasBareLf = text.Replace("\r\n", "", StringComparison.Ordinal).Contains('\n', StringComparison.Ordinal);
            if (hasCrlf && hasBareLf)
                mixedEolFiles.Add(Path.GetFileName(file));
        }

        expect(ps1Files.Count >= 6 && nonAsciiFiles.Count == 0 && mixedEolFiles.Count == 0,
            "every tools\\*.ps1 script is strictly ASCII-only (no BOM or non-ASCII bytes) with consistent line endings"
            + (nonAsciiFiles.Count > 0 ? " (non-ASCII: " + string.Join(", ", nonAsciiFiles) + ")" : "")
            + (mixedEolFiles.Count > 0 ? " (mixed EOL: " + string.Join(", ", mixedEolFiles) + ")" : ""));

        // 2. Static contract in tools\Release.ps1 (4+4 asset manifest + docs/INVARIANTS.md 5.9 hygiene gates).
        var releaseText = File.ReadAllText(releaseScript, Encoding.ASCII);
        expect(releaseText.Contains("'--noPortable'", StringComparison.Ordinal)
               && releaseText.Contains("function Finalize-VelopackAssets", StringComparison.Ordinal)
               && releaseText.Contains("function Assert-ReleaseAssetManifest", StringComparison.Ordinal)
               && releaseText.Contains("Finalize-VelopackAssets $velopackDir $Version", StringComparison.Ordinal)
               && releaseText.Contains("Assert-ReleaseAssetManifest $out $Version", StringComparison.Ordinal),
            "tools\\Release.ps1 passes --noPortable to vpk pack and runs Finalize-VelopackAssets + Assert-ReleaseAssetManifest");
        expect(releaseText.Contains("function Assert-CleanGitTree", StringComparison.Ordinal)
               && releaseText.Contains("function Assert-AsciiScripts", StringComparison.Ordinal)
               && releaseText.Contains("function Assert-NoIconResources", StringComparison.Ordinal)
               && releaseText.Contains("function Assert-NoCompetitorBrands", StringComparison.Ordinal)
               && releaseText.Contains("Assert-CleanGitTree $repo", StringComparison.Ordinal)
               && releaseText.Contains("Assert-AsciiScripts $repo", StringComparison.Ordinal)
               && releaseText.Contains("Assert-NoIconResources $repo", StringComparison.Ordinal)
               && releaseText.Contains("Assert-NoCompetitorBrands $repo", StringComparison.Ordinal)
               && releaseText.Contains("HasIcon", StringComparison.Ordinal),
            "tools\\Release.ps1 enforces 100% of docs/INVARIANTS.md 5.9 (repo-wide untracked check, ASCII scripts, zero .ico/PE icon resources, zero competitor brands)");

        // 3. Execute the real Windows PowerShell 5.1 parser + extracted functions against positive and negative staging trees and git repos.
        var temp = Path.Combine(Path.GetTempPath(), "HandPeg.ReleaseManifestTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var harnessPath = Path.Combine(temp, "VerifyReleaseManifest.ps1");
            File.WriteAllText(harnessPath, BuildPowerShellHarness(), Encoding.ASCII);
            var (exit, stdout, stderr) = RunProcess("powershell.exe",
                ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", harnessPath, "-ReleaseScript", releaseScript, "-WorkDir", temp, "-RepoRoot", root]);

            var lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.Ordinal);
            expect(exit == 0 && lines.Contains("PARSE_OK"),
                "tools\\Release.ps1 parses cleanly under Windows PowerShell 5.1 with zero syntax errors" + (exit == 0 ? "" : ": " + stderr.Trim()));
            expect(lines.Contains("CLEAN_MANIFEST_OK"),
                "Finalize-VelopackAssets strips duplicate *-Portable.zip, RELEASES*, and assets.*.json, renames Setup.exes uniformly, and passes the 4+4 manifest check");
            expect(lines.Contains("REJECT_DUP_PORTABLE_OK")
                   && lines.Contains("REJECT_LEGACY_RELEASES_OK")
                   && lines.Contains("REJECT_LEGACY_RELEASES_ARM64_OK")
                   && lines.Contains("REJECT_ASSETS_JSON_OK")
                   && lines.Contains("REJECT_UNRENAMED_SETUP_OK")
                   && lines.Contains("REJECT_EXTRA_ROOT_ARCHIVE_OK")
                   && lines.Contains("REJECT_MISSING_FEED_OK")
                   && lines.Contains("REJECT_CORRUPT_FEED_OK"),
                "Assert-ReleaseAssetManifest throws on duplicate Portable.zip, legacy RELEASES*, assets.*.json, un-renamed Setup.exe, extra root archives, missing assets, and mismatched update feeds");
            expect(lines.Contains("REPO_HYGIENE_OK")
                   && lines.Contains("CLEAN_GIT_OK")
                   && lines.Contains("REJECT_UNTRACKED_OUTSIDE_SRC_OK")
                   && lines.Contains("REJECT_TRACKED_ICO_OK")
                   && lines.Contains("REJECT_CSPROJ_APP_ICON_OK")
                   && lines.Contains("REJECT_PE_ICON_RESOURCE_OK")
                   && lines.Contains("ACCEPT_PE_VERSION_ONLY_OK")
                   && lines.Contains("REJECT_BRAND_HIT_OK"),
                "Release.ps1 5.9 gates pass on the repo and reject untracked files outside src/, tracked .ico, <ApplicationIcon>, PE RT_GROUP_ICON, and brand-name hits");
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    private static string BuildPowerShellHarness() => """
        param([string]$ReleaseScript, [string]$WorkDir, [string]$RepoRoot)
        $ErrorActionPreference = 'Stop'

        $tokens = $null
        $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($ReleaseScript, [ref]$tokens, [ref]$errors)
        if ($errors.Count -gt 0) {
            throw ("Parse errors in Release.ps1: " + (($errors | ForEach-Object { $_.Message }) -join '; '))
        }
        Write-Output 'PARSE_OK'

        foreach ($fnName in 'Run-Git', 'RvaToOffset', 'PeHeader', 'Assert-CleanGitTree', 'Assert-AsciiScripts', 'Assert-NoIconResources', 'Assert-NoCompetitorBrands', 'Finalize-VelopackAssets', 'Assert-ReleaseAssetManifest') {
            $fn = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $fnName }, $true)
            if ($null -eq $fn) { throw "Function $fnName not found in Release.ps1" }
            Invoke-Expression $fn.Extent.Text
        }

        function New-CleanStage([string]$name, [string]$ver) {
            $dir = Join-Path $WorkDir $name
            $vdir = Join-Path $dir 'velopack'
            New-Item -ItemType Directory -Force -Path $vdir | Out-Null
            Set-Content -LiteralPath (Join-Path $dir 'release.txt') -Value "HandPeg $ver" -Encoding Ascii
            Set-Content -LiteralPath (Join-Path $dir 'release-notes.md') -Value "## HandPeg v$ver" -Encoding Ascii
            [IO.File]::WriteAllBytes((Join-Path $dir "HandPeg-$ver-win-x64-Portable.zip"), [byte[]]@(0x50, 0x4B, 0x05, 0x06))
            [IO.File]::WriteAllBytes((Join-Path $dir "HandPeg-$ver-win-arm64-Portable.zip"), [byte[]]@(0x50, 0x4B, 0x05, 0x06))

            [IO.File]::WriteAllBytes((Join-Path $vdir 'HandPeg-win-Setup.exe'), [byte[]]@(0x4D, 0x5A, 0x90, 0x00))
            [IO.File]::WriteAllBytes((Join-Path $vdir 'HandPeg-win-arm64-Setup.exe'), [byte[]]@(0x4D, 0x5A, 0x90, 0x00))
            [IO.File]::WriteAllBytes((Join-Path $vdir 'HandPeg-win-Portable.zip'), [byte[]]@(0x50, 0x4B))
            [IO.File]::WriteAllBytes((Join-Path $vdir 'HandPeg-win-arm64-Portable.zip'), [byte[]]@(0x50, 0x4B))
            Set-Content -LiteralPath (Join-Path $vdir 'RELEASES') -Value 'legacy' -Encoding Ascii
            Set-Content -LiteralPath (Join-Path $vdir 'RELEASES-win-arm64') -Value 'legacy' -Encoding Ascii
            Set-Content -LiteralPath (Join-Path $vdir 'assets.win.json') -Value '[]' -Encoding Ascii
            Set-Content -LiteralPath (Join-Path $vdir 'assets.win-arm64.json') -Value '[]' -Encoding Ascii
            [IO.File]::WriteAllBytes((Join-Path $vdir "HandPeg-$ver-full.nupkg"), [byte[]]@(0x50, 0x4B, 0x03, 0x04))
            [IO.File]::WriteAllBytes((Join-Path $vdir "HandPeg-$ver-win-arm64-full.nupkg"), [byte[]]@(0x50, 0x4B, 0x03, 0x04))
            Set-Content -LiteralPath (Join-Path $vdir 'releases.win.json') -Value ('{"Assets":[{"PackageId":"HandPeg","Version":"' + $ver + '","Type":"Full","FileName":"HandPeg-' + $ver + '-full.nupkg"}]}') -Encoding Ascii
            Set-Content -LiteralPath (Join-Path $vdir 'releases.win-arm64.json') -Value ('{"Assets":[{"PackageId":"HandPeg","Version":"' + $ver + '","Type":"Full","FileName":"HandPeg-' + $ver + '-win-arm64-full.nupkg"}]}') -Encoding Ascii
            return $dir
        }

        function Expect-Throws([scriptblock]$action, [string]$tag) {
            $threw = $false
            try { & $action | Out-Null } catch { $threw = $true }
            if (-not $threw) { throw "Expected failure for $tag but gate succeeded" }
            Write-Output $tag
        }

        $ver = '6.1.0'
        $clean = New-CleanStage 'clean' $ver
        Finalize-VelopackAssets (Join-Path $clean 'velopack') $ver
        $assets = Assert-ReleaseAssetManifest $clean $ver
        $names = @($assets | ForEach-Object { Split-Path -Leaf $_ } | Sort-Object)
        $expected = @(
            "HandPeg-$ver-full.nupkg",
            "HandPeg-$ver-win-arm64-full.nupkg",
            "HandPeg-$ver-win-arm64-Portable.zip",
            "HandPeg-$ver-win-arm64-Setup.exe",
            "HandPeg-$ver-win-x64-Portable.zip",
            "HandPeg-$ver-win-x64-Setup.exe",
            'releases.win-arm64.json',
            'releases.win.json'
        ) | Sort-Object
        if ($assets.Count -ne 8 -or (($names -join '|') -cne ($expected -join '|'))) {
            throw ("Manifest mismatch: got " + ($names -join ', '))
        }
        Write-Output 'CLEAN_MANIFEST_OK'

        $s1 = New-CleanStage 'dup-portable' $ver
        Finalize-VelopackAssets (Join-Path $s1 'velopack') $ver
        [IO.File]::WriteAllBytes((Join-Path $s1 'velopack\HandPeg-win-Portable.zip'), [byte[]]@(1, 2))
        Expect-Throws { Assert-ReleaseAssetManifest $s1 $ver } 'REJECT_DUP_PORTABLE_OK'

        $s2 = New-CleanStage 'legacy-releases' $ver
        Finalize-VelopackAssets (Join-Path $s2 'velopack') $ver
        Set-Content -LiteralPath (Join-Path $s2 'velopack\RELEASES') -Value 'legacy' -Encoding Ascii
        Expect-Throws { Assert-ReleaseAssetManifest $s2 $ver } 'REJECT_LEGACY_RELEASES_OK'

        $s3 = New-CleanStage 'legacy-releases-arm64' $ver
        Finalize-VelopackAssets (Join-Path $s3 'velopack') $ver
        Set-Content -LiteralPath (Join-Path $s3 'velopack\RELEASES-win-arm64') -Value 'legacy' -Encoding Ascii
        Expect-Throws { Assert-ReleaseAssetManifest $s3 $ver } 'REJECT_LEGACY_RELEASES_ARM64_OK'

        $s4 = New-CleanStage 'assets-json' $ver
        Finalize-VelopackAssets (Join-Path $s4 'velopack') $ver
        Set-Content -LiteralPath (Join-Path $s4 'velopack\assets.win.json') -Value '[]' -Encoding Ascii
        Expect-Throws { Assert-ReleaseAssetManifest $s4 $ver } 'REJECT_ASSETS_JSON_OK'

        $s5 = New-CleanStage 'unrenamed-setup' $ver
        Finalize-VelopackAssets (Join-Path $s5 'velopack') $ver
        Move-Item -LiteralPath (Join-Path $s5 "velopack\HandPeg-$ver-win-x64-Setup.exe") -Destination (Join-Path $s5 'velopack\HandPeg-win-Setup.exe')
        Expect-Throws { Assert-ReleaseAssetManifest $s5 $ver } 'REJECT_UNRENAMED_SETUP_OK'

        $s6 = New-CleanStage 'extra-root' $ver
        Finalize-VelopackAssets (Join-Path $s6 'velopack') $ver
        [IO.File]::WriteAllBytes((Join-Path $s6 'HandPeg-stray.zip'), [byte[]]@(1, 2))
        Expect-Throws { Assert-ReleaseAssetManifest $s6 $ver } 'REJECT_EXTRA_ROOT_ARCHIVE_OK'

        $s7 = New-CleanStage 'missing-feed' $ver
        Finalize-VelopackAssets (Join-Path $s7 'velopack') $ver
        Remove-Item -LiteralPath (Join-Path $s7 'velopack\releases.win-arm64.json') -Force
        Expect-Throws { Assert-ReleaseAssetManifest $s7 $ver } 'REJECT_MISSING_FEED_OK'

        $s8 = New-CleanStage 'corrupt-feed' $ver
        Finalize-VelopackAssets (Join-Path $s8 'velopack') $ver
        Set-Content -LiteralPath (Join-Path $s8 'velopack\releases.win.json') -Value '{"Assets":[{"PackageId":"HandPeg","Version":"6.1.0","Type":"Full","FileName":"HandPeg-6.0.0-full.nupkg"}]}' -Encoding Ascii
        Expect-Throws { Assert-ReleaseAssetManifest $s8 $ver } 'REJECT_CORRUPT_FEED_OK'

        # Section 5.9 parity: live repo hygiene + synthetic temp git repo and PE resource tests.
        Assert-AsciiScripts $RepoRoot
        Assert-NoIconResources $RepoRoot @()
        Assert-NoCompetitorBrands $RepoRoot
        Write-Output 'REPO_HYGIENE_OK'

        function New-SyntheticPe([string]$path, [uint32]$resourceTypeId) {
            $buf = New-Object byte[] 0x400
            $buf[0] = 0x4D; $buf[1] = 0x5A
            [BitConverter]::GetBytes([int]0x80).CopyTo($buf, 0x3C)
            $pe = 0x80
            $buf[$pe] = 0x50; $buf[$pe + 1] = 0x45
            [BitConverter]::GetBytes([uint16]0x8664).CopyTo($buf, $pe + 4)
            [BitConverter]::GetBytes([uint16]1).CopyTo($buf, $pe + 6)
            [BitConverter]::GetBytes([uint16]0xF0).CopyTo($buf, $pe + 20)
            $opt = $pe + 24
            [BitConverter]::GetBytes([uint16]0x20B).CopyTo($buf, $opt)
            [BitConverter]::GetBytes([uint16]2).CopyTo($buf, $opt + 68)
            $dirs = $opt + 112
            [BitConverter]::GetBytes([uint32]0x2000).CopyTo($buf, $dirs + 2 * 8)
            [BitConverter]::GetBytes([uint32]0x40).CopyTo($buf, $dirs + 2 * 8 + 4)
            $sec = $opt + 0xF0
            [BitConverter]::GetBytes([uint32]0x100).CopyTo($buf, $sec + 8)
            [BitConverter]::GetBytes([uint32]0x2000).CopyTo($buf, $sec + 12)
            [BitConverter]::GetBytes([uint32]0x100).CopyTo($buf, $sec + 16)
            [BitConverter]::GetBytes([uint32]0x200).CopyTo($buf, $sec + 20)
            $res = 0x200
            [BitConverter]::GetBytes([uint16]0).CopyTo($buf, $res + 12)
            [BitConverter]::GetBytes([uint16]1).CopyTo($buf, $res + 14)
            [BitConverter]::GetBytes([uint32]$resourceTypeId).CopyTo($buf, $res + 16)
            [IO.File]::WriteAllBytes($path, $buf)
        }

        $gitRepo = Join-Path $WorkDir 'temp-repo'
        New-Item -ItemType Directory -Force -Path (Join-Path $gitRepo 'tools') | Out-Null
        & git.exe -C $gitRepo init -q
        & git.exe -C $gitRepo config user.email 'test@example.com'
        & git.exe -C $gitRepo config user.name 'Test'
        Set-Content -LiteralPath (Join-Path $gitRepo 'app.csproj') -Value '<Project></Project>' -Encoding Ascii
        & git.exe -C $gitRepo add .
        & git.exe -C $gitRepo commit -q -m 'init'
        Assert-CleanGitTree $gitRepo
        Assert-NoIconResources $gitRepo @()
        Assert-NoCompetitorBrands $gitRepo
        Write-Output 'CLEAN_GIT_OK'

        Set-Content -LiteralPath (Join-Path $gitRepo 'tools\untracked.cs') -Value '// stray' -Encoding Ascii
        Expect-Throws { Assert-CleanGitTree $gitRepo } 'REJECT_UNTRACKED_OUTSIDE_SRC_OK'
        Remove-Item -LiteralPath (Join-Path $gitRepo 'tools\untracked.cs') -Force

        [IO.File]::WriteAllBytes((Join-Path $gitRepo 'app.ico'), [byte[]]@(0, 0, 1, 0))
        & git.exe -C $gitRepo add 'app.ico'
        & git.exe -C $gitRepo commit -q -m 'ico'
        Expect-Throws { Assert-NoIconResources $gitRepo @() } 'REJECT_TRACKED_ICO_OK'
        & git.exe -C $gitRepo rm -q -f 'app.ico'
        & git.exe -C $gitRepo commit -q -m 'rm ico'

        Set-Content -LiteralPath (Join-Path $gitRepo 'app.csproj') -Value '<Project><PropertyGroup><ApplicationIcon>app.ico</ApplicationIcon></PropertyGroup></Project>' -Encoding Ascii
        Expect-Throws { Assert-NoIconResources $gitRepo @() } 'REJECT_CSPROJ_APP_ICON_OK'
        Set-Content -LiteralPath (Join-Path $gitRepo 'app.csproj') -Value '<Project></Project>' -Encoding Ascii

        $pubIcon = Join-Path $WorkDir 'pub-icon'
        New-Item -ItemType Directory -Force -Path $pubIcon | Out-Null
        New-SyntheticPe (Join-Path $pubIcon 'HandPeg.exe') 14
        Expect-Throws { Assert-NoIconResources $gitRepo @($pubIcon) } 'REJECT_PE_ICON_RESOURCE_OK'

        $pubVer = Join-Path $WorkDir 'pub-ver'
        New-Item -ItemType Directory -Force -Path $pubVer | Out-Null
        New-SyntheticPe (Join-Path $pubVer 'HandPeg.exe') 16
        Assert-NoIconResources $gitRepo @($pubVer)
        Write-Output 'ACCEPT_PE_VERSION_ONLY_OK'

        # Compute FNV-1a-64 + SHA-256 of a synthetic sentinel marker so brand scanning is tested without storing any brand name.
        $sentinelBytes = [Text.Encoding]::ASCII.GetBytes('acme_nle_test')
        [uint64]$sFnv = 14695981039346656037
        $sha = [Security.Cryptography.SHA256]::Create()
        $sSha = [BitConverter]::ToString($sha.ComputeHash($sentinelBytes)).Replace('-', '').ToLowerInvariant()
        Add-Type -TypeDefinition 'public static class FnvTestHelper { public static ulong Hash(byte[] b) { ulong h = 14695981039346656037UL; for (int i = 0; i < b.Length; i++) { unchecked { h ^= b[i]; h *= 1099511628211UL; } } return h; } }'
        $sFnv = [FnvTestHelper]::Hash($sentinelBytes)
        $extra = @(@{ Len = $sentinelBytes.Length; Fnv = $sFnv; Sha = $sSha })
        Set-Content -LiteralPath (Join-Path $gitRepo 'notes.txt') -Value 'PrefixAcme_NLE_TestSuffix' -Encoding Ascii
        & git.exe -C $gitRepo add 'notes.txt'
        & git.exe -C $gitRepo commit -q -m 'brand sentinel'
        Expect-Throws { Assert-NoCompetitorBrands $gitRepo -ExtraDigests $extra } 'REJECT_BRAND_HIT_OK'
        """;

    private static byte[] MakeFakeDxbcWithSfi0(ulong flags)
    {
        var bytes = new byte[56];
        bytes[0] = (byte)'D';
        bytes[1] = (byte)'X';
        bytes[2] = (byte)'B';
        bytes[3] = (byte)'C';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28, 4), 1);  // 1 part
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(32, 4), 40); // part 0 offset = 40
        bytes[40] = (byte)'S';
        bytes[41] = (byte)'F';
        bytes[42] = (byte)'I';
        bytes[43] = (byte)'0';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(44, 4), 8);  // part size = 8
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(48, 8), flags);
        return bytes;
    }

    private static string ResolveDxcPath(string repoRoot)
    {
        var props = XDocument.Load(Path.Combine(repoRoot, "tools", "PortableBootstrap", "AgilitySdk.props"));
        var dxcVersion = props.Descendants("HandPegDxcPackageVersion").First().Value.Trim();
        var nugetRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (string.IsNullOrWhiteSpace(nugetRoot))
            nugetRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        return Path.Combine(nugetRoot, "microsoft.direct3d.dxc", dxcVersion, "build", "native", "bin", arch, "dxc.exe");
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(string fileName, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Failed to start {fileName}");
        var errTask = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, errTask.GetAwaiter().GetResult());
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
