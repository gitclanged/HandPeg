# Builds a HandPeg release from clean obj and bin folders: the framework-dependent win-x64 and win-arm64 publishes, the NativeAOT
# bootstrapper of each processor (tools\PortableBootstrap) as HandPeg.exe in both kinds of release file - the two canonical portable zips
# (HandPeg-<Version>-win-<arch>-Portable.zip, each with an empty portable folder) and the Velopack packages, one channel per processor
# (win: HandPeg-<Version>-win-x64-Setup.exe, releases.win.json, HandPeg-<Version>-full.nupkg; win-arm64: HandPeg-<Version>-win-arm64-Setup.exe,
# releases.win-arm64.json, HandPeg-<Version>-win-arm64-full.nupkg; --noPortable suppresses duplicate Velopack portable zips and legacy RELEASES
# files are removed) - and checks every file and the exact 4+4 release asset manifest before finishing. Each publish carries
# HandPeg.AiWorker.exe (tools\AiWorker: every AI model runs in it) and is built with IncludeCorridorKey=false; tools\CorridorKeyGate.ps1
# refuses a release whose files name CorridorKey. Nothing is tagged, pushed or published here: the files wait for an upload by hand.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\Release.ps1 [-OutDir <folder>] [-Scorecard <scorecard.json>] [-SkipTests]
#
# Gates, in order (each refuses the release with a message):
#   1. One version: HandPegApp.csproj's Version (X.Y.Z) with AssemblyVersion and FileVersion X.Y.Z.0, the same in HandPegBootstrap.csproj,
#      and its release notes: a "## HandPeg vX.Y.Z" section in CHANGELOG.md, copied beside the release files as release-notes.md (UTF-8,
#      no BOM) for the GitHub release.
#   2. A clean tree & hygiene (docs/INVARIANTS.md 5.9): no change to a tracked file, no untracked file anywhere in the repo, strictly
#      7-bit ASCII tools\*.ps1 scripts, zero .ico files or embedded icon resources, zero competitor NLE brand names in tracked files,
#      and the tag vX.Y.Z, when it already exists, must point at HEAD.
#   3. Tests: a passing full AutoTest scorecard for HEAD (-Scorecard), else tools\GoldenTests.ps1 run here. -SkipTests skips this gate
#      and says so in the release folder's release.txt.
# A build in a ClangBoard branch sandbox (a HandPeg-branch-* clone, or a CLAUDE.md headed BRANCH SANDBOX) is a local check only: its
# release.txt and last line say it is not for publishing (a sandbox's work reaches main, and GitHub, through ClangBoard's merge).
# No icon (HandPeg ships none until a designed one is made) and no --framework (Setup must never install .NET machine-wide by itself).
# Needs the .NET 10 SDK, vpk (dotnet tool), and Visual Studio's C++ build tools (ARM64 and x64 compilers) for the NativeAOT linker of the
# bootstrapper and of Explorer's thumbnail handler (src\ShellThumbnails; HandPegApp.csproj's Release publish puts it in shell\ and only
# warns when the tools are missing, so it is checked here). -SkipVeloAppCheck passes vpk's --skipVeloAppCheck, for when vpk cannot see
# VelopackApp.Run in a package whose HandPeg.exe is native (the hooks are in HandPeg.dll, which the bootstrapper runs).
param([string]$OutDir, [string]$Scorecard, [switch]$SkipTests, [switch]$SkipVeloAppCheck)
$ErrorActionPreference = 'Stop'

# The repository: the first folder up from this script holding HandPegApp.csproj.
$repo = $PSScriptRoot
while ($repo -and -not (Test-Path -LiteralPath (Join-Path $repo 'HandPegApp.csproj'))) { $repo = Split-Path -Parent $repo }
if (-not $repo) { throw "HandPegApp.csproj was not found above $PSScriptRoot" }
$boot = Join-Path $repo 'tools\PortableBootstrap'
$vpk = Join-Path $env:USERPROFILE '.dotnet\tools\vpk.exe'

function Run([string]$exe, [string[]]$arguments) {
    Write-Host ("> " + $exe + ' ' + ($arguments -join ' '))
    $previous = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { & $exe @arguments 2>&1 | ForEach-Object { "$_" } | Where-Object { $_ -match 'warning|error|->|Successfully|Completed|Creating|Done|WARN|WRN|ERR|VelopackApp' } | ForEach-Object { Write-Host $_ } }
    finally { $ErrorActionPreference = $previous }
    if ($LASTEXITCODE -ne 0) { throw "$exe failed with exit code $LASTEXITCODE" }
}

function Run-Git([string]$repoDir, [string[]]$arguments) {
    $previous = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    # git.exe, not git: PowerShell resolves names to functions before programs (case-insensitively), so 'git' is this function.
    try { $output = & git.exe -C $repoDir @arguments 2>$null } finally { $ErrorActionPreference = $previous }
    # Always an array of lines (empty when git printed nothing): a bare return unrolls one line into a string, whose [0] is a character.
    return , @($output | Where-Object { $null -ne $_ })
}

function Git([string[]]$arguments) {
    return , (Run-Git $repo $arguments)
}

# Repo-wide clean git tree gate (docs/INVARIANTS.md 5.9): zero modified tracked files and zero untracked files anywhere in the repo.
function Assert-CleanGitTree([string]$repoDir) {
    $changed = Run-Git $repoDir @('status', '--porcelain', '--untracked-files=no')
    if ($changed.Count -gt 0) { throw "Tracked files are changed (commit first):`n$($changed -join "`n")" }
    $untracked = Run-Git $repoDir @('ls-files', '--others', '--exclude-standard')
    if ($untracked.Count -gt 0) { throw "Untracked files in repository (commit, ignore or remove first):`n$($untracked -join "`n")" }
}

# Strictly 7-bit ASCII tools\*.ps1 gate (docs/INVARIANTS.md 5.9): Windows PowerShell 5.1 misparses UTF-8 without BOM.
function Assert-AsciiScripts([string]$repoDir) {
    $toolsDir = Join-Path $repoDir 'tools'
    if (-not (Test-Path -LiteralPath $toolsDir)) { return }
    $bad = @()
    foreach ($script in @(Get-ChildItem -LiteralPath $toolsDir -Filter '*.ps1' -File)) {
        $bytes = [IO.File]::ReadAllBytes($script.FullName)
        foreach ($b in $bytes) {
            if ($b -gt 127) { $bad += $script.Name; break }
        }
    }
    if ($bad.Count -gt 0) { throw "Non-ASCII bytes in tools\*.ps1 (must be 7-bit ASCII): $($bad -join ', ')" }
}

# Zero .ico / embedded icon resource gate (docs/INVARIANTS.md 5.9, Law 4): no tracked .ico files, no <ApplicationIcon>/<Win32Icon>
# in .csproj/.props files, no .ico files in publish folders, and no RT_ICON (3) or RT_GROUP_ICON (14) resources in built HandPeg PEs.
function Assert-NoIconResources([string]$repoDir, [string[]]$publishDirs = @()) {
    $trackedIco = Run-Git $repoDir @('ls-files', '--', '*.ico')
    if ($trackedIco.Count -gt 0) { throw "Tracked .ico files are forbidden until a human-designed icon is provided: $($trackedIco -join ', ')" }

    $repoPrefix = (Resolve-Path -LiteralPath $repoDir).Path.TrimEnd('\') + '\'
    $projectFiles = @(Get-ChildItem -LiteralPath $repoDir -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object {
            $_.Extension -in '.csproj', '.props' -and
            $_.FullName.Substring($repoPrefix.Length) -notmatch '(^|\\)(obj|bin|local|\.git)\\'
        })
    $iconProps = @()
    foreach ($proj in $projectFiles) {
        $text = [IO.File]::ReadAllText($proj.FullName)
        if ($text -match '<(ApplicationIcon|Win32Icon)\b[^>]*>[^<\s]+</\1>') {
            $iconProps += $proj.FullName
        }
    }
    if ($iconProps.Count -gt 0) { throw "Project files embed an icon (<ApplicationIcon>/<Win32Icon>): $($iconProps -join ', ')" }

    foreach ($dir in @($publishDirs | Where-Object { $_ })) {
        if (-not (Test-Path -LiteralPath $dir)) { continue }
        $shippedIco = @(Get-ChildItem -LiteralPath $dir -Recurse -File -Filter '*.ico' -ErrorAction SilentlyContinue)
        if ($shippedIco.Count -gt 0) { throw "Published folder $dir contains .ico files: $(($shippedIco | ForEach-Object { $_.Name }) -join ', ')" }
        $binaries = @(Get-ChildItem -LiteralPath $dir -Recurse -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -like 'HandPeg*.exe' -or $_.Name -like 'HandPeg*.dll' })
        foreach ($bin in $binaries) {
            $hdr = PeHeader $bin.FullName
            if ($hdr.HasIcon) { throw "Published binary $($bin.FullName) embeds a Win32 icon resource (RT_ICON / RT_GROUP_ICON)" }
        }
    }
}

# Zero competitor NLE brand names in tracked files gate (docs/INVARIANTS.md 5.9, CLAUDE.md section 3).
# Matches case-insensitive substrings across all git-tracked text files using one-way FNV-1a-64 + SHA-256 digests (zero brand names stored).
function Assert-NoCompetitorBrands([string]$repoDir, [object[]]$ExtraDigests = @()) {
    if (-not ([Management.Automation.PSTypeName]'HandPegBrandScanner').Type) {
        Add-Type -TypeDefinition @'
using System;
using System.Security.Cryptography;

public static class HandPegBrandScanner
{
    public static bool ContainsAny(byte[] raw, int[] lengths, ulong[] fnvs, string[] sha256s)
    {
        if (raw == null || raw.Length == 0 || lengths == null || lengths.Length == 0)
            return false;
        int probe = raw.Length < 8192 ? raw.Length : 8192;
        for (int i = 0; i < probe; i++)
        {
            if (raw[i] == 0)
                return false;
        }

        int minLen = int.MaxValue;
        int maxLen = 0;
        for (int k = 0; k < lengths.Length; k++)
        {
            if (lengths[k] < minLen) minLen = lengths[k];
            if (lengths[k] > maxLen) maxLen = lengths[k];
        }
        if (minLen <= 0 || raw.Length < minLen)
            return false;

        byte[] lower = new byte[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            byte b = raw[i];
            lower[i] = (b >= (byte)'A' && b <= (byte)'Z') ? (byte)(b + 32) : b;
        }

        using (SHA256 sha = SHA256.Create())
        {
            int lastStart = lower.Length - minLen;
            for (int i = 0; i <= lastStart; i++)
            {
                int avail = lower.Length - i;
                int limit = avail < maxLen ? avail : maxLen;
                ulong h = 14695981039346656037UL;
                for (int j = 0; j < limit; j++)
                {
                    unchecked
                    {
                        h ^= lower[i + j];
                        h *= 1099511628211UL;
                    }
                    int len = j + 1;
                    if (len < minLen)
                        continue;
                    for (int k = 0; k < lengths.Length; k++)
                    {
                        if (lengths[k] != len || fnvs[k] != h)
                            continue;
                        byte[] digest = sha.ComputeHash(lower, i, len);
                        string hex = BitConverter.ToString(digest).Replace("-", "").ToLowerInvariant();
                        if (hex == sha256s[k])
                            return true;
                    }
                }
            }
        }
        return false;
    }
}
'@
    }

    $digests = @(
        @{ Len = 5;  Fnv = [Convert]::ToUInt64('41681AB6D2AABA01', 16); Sha = '65ea0d9bd9dec84aac1265a5309897444116b12fd92b914d6e3a82beab17aae0' },
        @{ Len = 5;  Fnv = [Convert]::ToUInt64('339CF2A53D72880D', 16); Sha = '51e7cafc22bd5d0ad712524971565bc8d8b5a20849176b08d056eb2f4d16c204' },
        @{ Len = 7;  Fnv = [Convert]::ToUInt64('CE1952894342A687', 16); Sha = '7a62c1187b4217e70a6661e2182c744a5d8cd555f5f5d5d66ff5fdcadeeda0d7' },
        @{ Len = 10; Fnv = [Convert]::ToUInt64('576616D2F0B56E2F', 16); Sha = '17d912b8a4d381a1880f15af9e8cca57afe2ba1ee31dfc2a38735467413d7663' },
        @{ Len = 8;  Fnv = [Convert]::ToUInt64('55D9341755D5DFCE', 16); Sha = 'a7518cc15100be58c0129e68d206121e725e85c8f911352b7647a1b84a5be090' },
        @{ Len = 6;  Fnv = [Convert]::ToUInt64('643F934046D5A869', 16); Sha = '32161e08e0f2abdf7c0fb1869be703ffcf11500aa031aa0e0c5a0cf98d034259' },
        @{ Len = 9;  Fnv = [Convert]::ToUInt64('38F5495E14098AF3', 16); Sha = '01a51b61741fdc43924ba1bd2d245e15f9c57f59ee7048e988e5841f122570a2' }
    )
    if ($ExtraDigests -and $ExtraDigests.Count -gt 0) { $digests = @($digests + $ExtraDigests) }
    [int[]]$lens = @($digests | ForEach-Object { [int]$_.Len })
    [uint64[]]$fnvs = @($digests | ForEach-Object { [uint64]$_.Fnv })
    [string[]]$shas = @($digests | ForEach-Object { [string]$_.Sha })

    $tracked = Run-Git $repoDir @('ls-files')
    $hits = @()
    foreach ($rel in $tracked) {
        if (-not $rel) { continue }
        $full = Join-Path $repoDir ($rel -replace '/', '\')
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
        $bytes = [IO.File]::ReadAllBytes($full)
        if ([HandPegBrandScanner]::ContainsAny($bytes, $lens, $fnvs, $shas)) {
            $hits += $rel
        }
    }
    if ($hits.Count -gt 0) {
        throw "Competitor NLE brand name found in tracked files (must be 0 hits):`n$($hits -join "`n")"
    }
}

# ----- Gate 1: one version -----
function VersionTrio([string]$project) {
    $xml = [xml](Get-Content -LiteralPath $project -Raw)
    $group = @($xml.Project.PropertyGroup | Where-Object { $_.Version })[0]
    return @([string]$group.Version, [string]$group.AssemblyVersion, [string]$group.FileVersion)
}
$app = VersionTrio (Join-Path $repo 'HandPegApp.csproj')
$bootVersion = VersionTrio (Join-Path $boot 'HandPegBootstrap.csproj')
$Version = $app[0]
if ($Version -notmatch '^\d+\.\d+\.\d+$' -or $app[1] -ne "$Version.0" -or $app[2] -ne "$Version.0") {
    throw "HandPegApp.csproj: Version/AssemblyVersion/FileVersion must be X.Y.Z/X.Y.Z.0/X.Y.Z.0, not $($app -join '/')"
}
if (($bootVersion -join '/') -ne ($app -join '/')) {
    throw "HandPegBootstrap.csproj's version ($($bootVersion -join '/')) differs from HandPegApp.csproj's ($($app -join '/'))"
}

# The version's release notes: CHANGELOG.md from its "## HandPeg vX.Y.Z" heading to the next "## " heading. No notes, no release.
$changelog = Join-Path $repo 'CHANGELOG.md'
if (-not (Test-Path -LiteralPath $changelog)) { throw "CHANGELOG.md was not found in $repo" }
$notesMatch = [regex]::Match([IO.File]::ReadAllText($changelog, [Text.Encoding]::UTF8), '(?ms)^## HandPeg v' + [regex]::Escape($Version) + '(?=[ \t\r\n]).*?(?=^## |\z)')
if (-not $notesMatch.Success) { throw "CHANGELOG.md has no '## HandPeg v$Version' section: write the release notes first" }
$releaseNotes = ($notesMatch.Value -replace "`r`n", "`n").TrimEnd() + "`n"

# A branch sandbox packages for local checks only (never published from).
$claudeNote = Join-Path $repo 'CLAUDE.md'
$sandbox = ((Split-Path -Leaf $repo) -match '-branch-') -or ((Test-Path -LiteralPath $claudeNote) -and (Select-String -LiteralPath $claudeNote -Pattern 'BRANCH SANDBOX' -SimpleMatch -Quiet))

# ----- Gate 2: a clean tree & repo hygiene (docs/INVARIANTS.md 5.9) -----
$head = (Git @('rev-parse', 'HEAD'))[0]
if (-not $head) { throw "$repo is not a git repository" }
Assert-CleanGitTree $repo
Assert-AsciiScripts $repo
Assert-NoIconResources $repo @()
Assert-NoCompetitorBrands $repo
$tagged = (Git @('rev-parse', '-q', '--verify', "refs/tags/v$Version^{commit}"))
if ($tagged.Count -gt 0 -and $tagged[0] -ne $head) { throw "Tag v$Version already exists at $($tagged[0]), not at HEAD $head" }

# ----- Gate 3: tests -----
$testNote = ''
if ($SkipTests) {
    $testNote = 'tests skipped (-SkipTests)'
    Write-Host "WARNING: $testNote"
}
elseif ($Scorecard) {
    $card = Get-Content -LiteralPath $Scorecard -Raw | ConvertFrom-Json
    if ($card.result -ne 'PASS' -or $card.mode -ne 'Full' -or $card.filter -or $card.commit -ne $head -or $card.dirty) {
        throw "The scorecard $Scorecard is not a passing, unfiltered Full run of a clean HEAD $head (result $($card.result), mode $($card.mode), filter '$($card.filter)', commit $($card.commit), dirty $($card.dirty))"
    }
    $testNote = "AutoTest Full PASS ($Scorecard)"
}
else {
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'tools\GoldenTests.ps1')
    if ($LASTEXITCODE -ne 0) { throw "The golden tests failed (exit $LASTEXITCODE)" }
    $testNote = 'tools\GoldenTests.ps1 passed'
}

# The output folder: local\releases\HandPeg-<version>-release in the workspace (the repository itself, or its parent when the
# repository is a child folder of the workspace).
if (-not $OutDir) {
    $workspace = $repo
    if (-not (Test-Path -LiteralPath (Join-Path $repo 'local')) -and (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $repo) 'local'))) { $workspace = Split-Path -Parent $repo }
    $OutDir = Join-Path $workspace "local\releases\HandPeg-$Version-release"
}
$out = $OutDir

# NativeAOT finds the C++ linker through vswhere.exe, which the Visual Studio Installer does not put on PATH.
$env:PATH += ';' + (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer')

# ----- PE facts -----

# Where an address in a PE file's loaded image is in the file (through the section that holds it); -1 when no section does.
function RvaToOffset([byte[]]$bytes, [int]$sections, [int]$count, [uint32]$rva) {
    for ($i = 0; $i -lt $count; $i++) {
        $s = $sections + $i * 40
        $start = [BitConverter]::ToUInt32($bytes, $s + 12)
        $size = [Math]::Max([BitConverter]::ToUInt32($bytes, $s + 8), [BitConverter]::ToUInt32($bytes, $s + 16))
        if ($rva -ge $start -and $rva -lt $start + $size) { return [int]($rva - $start + [BitConverter]::ToUInt32($bytes, $s + 20)) }
    }
    return -1
}

# A PE file's machine (0x8664 x64, 0xAA64 ARM64), subsystem (2: a window program), whether it has a .NET header and is a DLL, the names
# it exports, whether it is marked CET-compatible (the debug directory's IMAGE_DEBUG_TYPE_EX_DLLCHARACTERISTICS entry, type 20, bit 0x1;
# ARM64 has none) and whether it is linked with Control Flow Guard (IMAGE_DLLCHARACTERISTICS_GUARD_CF, 0x4000).
function PeHeader([string]$path) {
    $bytes = [IO.File]::ReadAllBytes($path)
    $pe = [BitConverter]::ToInt32($bytes, 0x3C)
    $count = [BitConverter]::ToUInt16($bytes, $pe + 6)
    $optional = $pe + 24
    $sections = $optional + [BitConverter]::ToUInt16($bytes, $pe + 20)
    $magic = [BitConverter]::ToUInt16($bytes, $optional)
    $directories = $optional + $(if ($magic -eq 0x20B) { 112 } else { 96 })

    $exports = @()
    $exportRva = [BitConverter]::ToUInt32($bytes, $directories)
    if ($exportRva -ne 0) {
        $table = RvaToOffset $bytes $sections $count $exportRva
        $names = RvaToOffset $bytes $sections $count ([BitConverter]::ToUInt32($bytes, $table + 32))
        for ($i = 0; $i -lt [BitConverter]::ToUInt32($bytes, $table + 24); $i++) {
            $at = RvaToOffset $bytes $sections $count ([BitConverter]::ToUInt32($bytes, $names + $i * 4))
            $end = [Array]::IndexOf($bytes, [byte]0, $at)
            $exports += [Text.Encoding]::ASCII.GetString($bytes, $at, $end - $at)
        }
    }

    $cet = $false
    $debugRva = [BitConverter]::ToUInt32($bytes, $directories + 6 * 8)
    if ($debugRva -ne 0) {
        $debug = RvaToOffset $bytes $sections $count $debugRva
        $entries = [Math]::Floor([BitConverter]::ToUInt32($bytes, $directories + 6 * 8 + 4) / 28)
        for ($i = 0; $i -lt $entries; $i++) {
            $entry = $debug + $i * 28
            if ([BitConverter]::ToUInt32($bytes, $entry + 12) -eq 20) {
                $cet = ([BitConverter]::ToUInt32($bytes, [int][BitConverter]::ToUInt32($bytes, $entry + 24)) -band 1) -ne 0
            }
        }
    }

    $hasIcon = $false
    $resRva = [BitConverter]::ToUInt32($bytes, $directories + 2 * 8)
    if ($resRva -ne 0) {
        $res = RvaToOffset $bytes $sections $count $resRva
        if ($res -ge 0 -and $res + 16 -le $bytes.Length) {
            $namedCount = [BitConverter]::ToUInt16($bytes, $res + 12)
            $idCount = [BitConverter]::ToUInt16($bytes, $res + 14)
            $entryBase = $res + 16 + $namedCount * 8
            for ($i = 0; $i -lt $idCount; $i++) {
                $entry = $entryBase + $i * 8
                if ($entry + 8 -gt $bytes.Length) { break }
                $typeId = [BitConverter]::ToUInt32($bytes, $entry)
                if ($typeId -eq 3 -or $typeId -eq 14) { $hasIcon = $true; break }
            }
        }
    }

    return @{ Machine = [BitConverter]::ToUInt16($bytes, $pe + 4); Subsystem = [BitConverter]::ToUInt16($bytes, $optional + 68)
              Clr = [BitConverter]::ToUInt32($bytes, $directories + 14 * 8) -ne 0; Dll = ([BitConverter]::ToUInt16($bytes, $pe + 22) -band 0x2000) -ne 0
              Exports = $exports; Cet = $cet; Cfg = ([BitConverter]::ToUInt16($bytes, $optional + 70) -band 0x4000) -ne 0; HasIcon = $hasIcon }
}

# The D3D12 Agility SDK exports of a bootstrapper (Pass 6.0A): the UINT D3D12SDKVersion and the string D3D12SDKPath points to, read
# through the export table (the pointer is a virtual address: less the image base, it is an address in the image). Nulls when absent.
function AgilityExports([string]$path) {
    $bytes = [IO.File]::ReadAllBytes($path)
    $pe = [BitConverter]::ToInt32($bytes, 0x3C)
    $count = [BitConverter]::ToUInt16($bytes, $pe + 6)
    $optional = $pe + 24
    $sections = $optional + [BitConverter]::ToUInt16($bytes, $pe + 20)
    $imageBase = [BitConverter]::ToUInt64($bytes, $optional + 24)
    $directories = $optional + 112
    $result = @{ Version = $null; Path = $null }
    $exportRva = [BitConverter]::ToUInt32($bytes, $directories)
    if ($exportRva -eq 0) { return $result }
    $table = RvaToOffset $bytes $sections $count $exportRva
    $functions = RvaToOffset $bytes $sections $count ([BitConverter]::ToUInt32($bytes, $table + 28))
    $names = RvaToOffset $bytes $sections $count ([BitConverter]::ToUInt32($bytes, $table + 32))
    $ordinals = RvaToOffset $bytes $sections $count ([BitConverter]::ToUInt32($bytes, $table + 36))
    for ($i = 0; $i -lt [BitConverter]::ToUInt32($bytes, $table + 24); $i++) {
        $at = RvaToOffset $bytes $sections $count ([BitConverter]::ToUInt32($bytes, $names + $i * 4))
        $name = [Text.Encoding]::ASCII.GetString($bytes, $at, [Array]::IndexOf($bytes, [byte]0, $at) - $at)
        $rva = [BitConverter]::ToUInt32($bytes, $functions + 4 * [BitConverter]::ToUInt16($bytes, $ordinals + $i * 2))
        $data = RvaToOffset $bytes $sections $count $rva
        if ($name -eq 'D3D12SDKVersion') { $result.Version = [BitConverter]::ToUInt32($bytes, $data) }
        if ($name -eq 'D3D12SDKPath') {
            $text = RvaToOffset $bytes $sections $count ([uint32]([BitConverter]::ToUInt64($bytes, $data) - $imageBase))
            if ($text -ge 0) { $result.Path = [Text.Encoding]::ASCII.GetString($bytes, $text, [Array]::IndexOf($bytes, [byte]0, $text) - $text) }
        }
    }
    return $result
}

# The D3D12 runtime the release ships (tools\PortableBootstrap\AgilitySdk.props): the SDK version the bootstrapper exports, its path.
$agility = ([xml](Get-Content -LiteralPath (Join-Path $boot 'AgilitySdk.props') -Raw)).Project.PropertyGroup
$agilityVersion = [uint32]$agility.HandPegAgilitySdkVersion
$agilityPath = [string]$agility.HandPegAgilitySdkPath

# ----- Build -----

foreach ($rid in 'win-x64', 'win-arm64') {
    foreach ($dir in "obj\Release\net10.0-windows\$rid", "bin\Release\net10.0-windows\$rid", "src\ShellThumbnails\obj\Release\net10.0-windows\$rid", "src\ShellThumbnails\bin\Release\net10.0-windows\$rid",
                     "tools\PortableBootstrap\obj\Release\net10.0\$rid", "tools\PortableBootstrap\bin\Release\net10.0\$rid",
                     "tools\AiWorker\obj\Release\net10.0-windows\$rid", "tools\AiWorker\bin\Release\net10.0-windows\$rid") {
        $path = Join-Path $repo $dir
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
    }
}

foreach ($dir in 'publish-x64', 'publish-arm64', 'aiworker-x64', 'aiworker-arm64', 'pack-x64', 'pack-arm64', 'velopack', 'zip-x64', 'zip-arm64', 'check') {
    $path = Join-Path $out $dir
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
}
New-Item -ItemType Directory -Force -Path $out | Out-Null
$sandboxNote = @()
if ($sandbox) { $sandboxNote = @('branch sandbox build: a local check, not for publishing') }
@("HandPeg $Version", "commit $head", $testNote) + $sandboxNote | Out-File -FilePath (Join-Path $out 'release.txt') -Encoding ascii
[IO.File]::WriteAllText((Join-Path $out 'release-notes.md'), $releaseNotes, (New-Object Text.UTF8Encoding $false))

# IncludeCorridorKey=false whatever the environment holds (MSBuild reads environment variables as properties); checked below.
Run 'dotnet' @('publish', (Join-Path $repo 'HandPegApp.csproj'), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false', '-p:DebugType=none', '-p:IncludeCorridorKey=false', '-o', (Join-Path $out 'publish-x64'))
Run 'dotnet' @('publish', (Join-Path $repo 'HandPegApp.csproj'), '-c', 'Release', '-r', 'win-arm64', '--self-contained', 'false', '-p:DebugType=none', '-p:IncludeCorridorKey=false', '-o', (Join-Path $out 'publish-arm64'))

# HandPeg.AiWorker.exe beside HandPeg.dll (AiWorkerHost.DefaultProgram; every AI model runs in it), published on its own for each
# processor. Only its own files and any file the app's publish lacks are copied in (the app's HandPeg.dll, deps and runtimeconfig
# stay), so the shell\ and D3D12 checks below see the merged folder.
foreach ($pair in @(@{ Arch = 'x64'; Rid = 'win-x64'; Machine = 0x8664 }, @{ Arch = 'arm64'; Rid = 'win-arm64'; Machine = 0xAA64 })) {
    $worker = Join-Path $out ("aiworker-{0}" -f $pair.Arch)
    $publish = Join-Path $out ("publish-{0}" -f $pair.Arch)
    Run 'dotnet' @('publish', (Join-Path $repo 'tools\AiWorker\HandPegAiWorker.csproj'), '-c', 'Release', '-r', $pair.Rid, '--self-contained', 'false', '-p:DebugType=none', '-p:IncludeCorridorKey=false', '-o', $worker)
    $workerRoot = (Resolve-Path -LiteralPath $worker).Path
    foreach ($file in @(Get-ChildItem -LiteralPath $workerRoot -Recurse -File)) {
        $target = Join-Path $publish $file.FullName.Substring($workerRoot.Length).TrimStart('\')
        if ($file.Name -like 'HandPeg.AiWorker.*' -or -not (Test-Path -LiteralPath $target)) {
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $target -Force
        }
    }
    Remove-Item -LiteralPath $worker -Recurse -Force
    foreach ($file in 'HandPeg.AiWorker.exe', 'HandPeg.AiWorker.dll', 'HandPeg.AiWorker.runtimeconfig.json', 'HandPeg.AiWorker.deps.json') {
        if (-not (Test-Path -LiteralPath (Join-Path $publish $file))) { throw "publish-$($pair.Arch) lacks $file (tools\AiWorker)" }
    }
    $header = PeHeader (Join-Path $publish 'HandPeg.AiWorker.exe')
    if ($header.Clr -or $header.Machine -ne $pair.Machine -or $header.Subsystem -ne 2) { throw "publish-$($pair.Arch)'s HandPeg.AiWorker.exe is not the windowless apphost of its processor" }
    Write-Host ('publish-{0}: HandPeg.AiWorker.exe of its processor' -f $pair.Arch)
}

# No CorridorKey in a public release: no file named for it and none of HandPeg's own files holding the name.
& (Join-Path $repo 'tools\CorridorKeyGate.ps1') -Folder @((Join-Path $out 'publish-x64'), (Join-Path $out 'publish-arm64'))
Assert-NoIconResources $repo @((Join-Path $out 'publish-x64'), (Join-Path $out 'publish-arm64'))
Add-Content -LiteralPath (Join-Path $out 'release.txt') -Encoding Ascii -Value 'IncludeCorridorKey=false: no CorridorKey file, code or branding (tools\CorridorKeyGate.ps1); HandPeg.AiWorker.exe in both publishes'

# Explorer's thumbnail handler in each publish's shell\: HandPeg.ShellThumbnails.dll alone, a native DLL of the publish's processor
# exporting DllGetClassObject and DllCanUnloadNow, and CET-compatible on x64 (Explorer's surrogate may enforce shadow stacks).
foreach ($pair in @(@{ Arch = 'x64'; Machine = 0x8664 }, @{ Arch = 'arm64'; Machine = 0xAA64 })) {
    $shell = Join-Path $out ("publish-{0}\shell" -f $pair.Arch)
    $files = @(Get-ChildItem -LiteralPath $shell -File -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
    if ($files.Count -ne 1 -or $files[0] -ne 'HandPeg.ShellThumbnails.dll') {
        throw ("publish-{0}\shell must hold HandPeg.ShellThumbnails.dll alone (are the C++ build tools for {0} installed?), not: {1}" -f $pair.Arch, ($files -join ', '))
    }
    $dll = Join-Path $shell 'HandPeg.ShellThumbnails.dll'
    $header = PeHeader $dll
    if (-not $header.Dll -or $header.Clr -or $header.Machine -ne $pair.Machine -or $header.Exports -notcontains 'DllGetClassObject' -or $header.Exports -notcontains 'DllCanUnloadNow') {
        throw ('{0} is not the native thumbnail handler for {1} (machine 0x{2:X4}, DLL {3}, .NET header {4}, exports {5})' -f $dll, $pair.Arch, $header.Machine, $header.Dll, $header.Clr, ($header.Exports -join ' '))
    }
    if ($pair.Arch -eq 'x64' -and -not $header.Cet) { throw "$dll lost its CET-compatible mark" }
    Write-Host ('{0}: native, machine 0x{1:X4}, CET-compatible {2}, {3:N0} KB' -f $dll, $header.Machine, $header.Cet, ((Get-Item -LiteralPath $dll).Length / 1KB))
}

# The D3D12 runtime in each publish (Pass 6.0A): the Agility SDK's D3D12Core.dll, DXC's runtime and DirectStorage, each a DLL of the
# publish's processor; never the debug layer (Debug builds only).
foreach ($pair in @(@{ Arch = 'x64'; Machine = 0x8664 }, @{ Arch = 'arm64'; Machine = 0xAA64 })) {
    $publish = Join-Path $out ("publish-{0}" -f $pair.Arch)
    foreach ($file in 'D3D12\D3D12Core.dll', 'D3D12\dxcompiler.dll', 'D3D12\dxil.dll', 'dstorage.dll', 'dstoragecore.dll') {
        $dll = Join-Path $publish $file
        if (-not (Test-Path -LiteralPath $dll)) { throw "publish-$($pair.Arch) lacks $file (restore the Microsoft.Direct3D packages)" }
        $header = PeHeader $dll
        if (-not $header.Dll -or $header.Machine -ne $pair.Machine) { throw ('{0} is not a DLL for {1} (machine 0x{2:X4})' -f $dll, $pair.Arch, $header.Machine) }
    }
    if (Test-Path -LiteralPath (Join-Path $publish 'D3D12\d3d12SDKLayers.dll')) { throw "publish-$($pair.Arch) ships the D3D12 debug layer" }
    Write-Host ('publish-{0}: D3D12 Agility SDK {1}, DXC and DirectStorage of its processor' -f $pair.Arch, $agilityVersion)
}

# The HandPeg.exe of each processor: a native window program of it, linked with Control Flow Guard, and CET-compatible on x64
# (docs/DECISIONS.md D-07), checked before it goes into a zip or a package.
$bootstraps = @{}
foreach ($pair in @(@{ Arch = 'x64'; Rid = 'win-x64'; Machine = 0x8664 }, @{ Arch = 'arm64'; Rid = 'win-arm64'; Machine = 0xAA64 })) {
    Run 'dotnet' @('publish', (Join-Path $boot 'HandPegBootstrap.csproj'), '-c', 'Release', '-r', $pair.Rid)
    $exe = Join-Path $boot ("bin\Release\net10.0\{0}\publish\HandPegBootstrap.exe" -f $pair.Rid)
    $header = PeHeader $exe
    if ($header.Machine -ne $pair.Machine -or $header.Subsystem -ne 2 -or $header.Clr) {
        throw ('{0} is not a native window program for {1} (machine 0x{2:X4}, subsystem {3}, .NET header {4})' -f $exe, $pair.Rid, $header.Machine, $header.Subsystem, $header.Clr)
    }
    if (-not $header.Cfg) { throw "$exe is not linked with Control Flow Guard" }
    if ($pair.Arch -eq 'x64' -and -not $header.Cet) { throw "$exe is not marked CET-compatible (an obj folder left from an earlier build?)" }
    if ($header.HasIcon) { throw "$exe embeds a Win32 icon resource (RT_ICON / RT_GROUP_ICON)" }
    $exports = AgilityExports $exe
    if ($exports.Version -ne $agilityVersion -or $exports.Path -ne $agilityPath) {
        throw ('{0} does not export the Agility SDK (D3D12SDKVersion {1}, D3D12SDKPath {2}; AgilitySdk.props says {3}, {4})' -f $exe, $exports.Version, $exports.Path, $agilityVersion, $agilityPath)
    }
    Write-Host ('{0}: machine 0x{1:X4}, CET-compatible {2}, CFG {3}, D3D12SDKVersion {4} at {5}, {6:N0} KB' -f $exe, $header.Machine, $header.Cet, $header.Cfg, $exports.Version, $exports.Path, ((Get-Item -LiteralPath $exe).Length / 1KB))
    $bootstraps[$pair.Arch] = $exe
}

# ----- Portable zips -----
# The publish at the zip's root with the bootstrapper as its HandPeg.exe, and an empty portable folder. No script.
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
foreach ($arch in 'x64', 'arm64') {
    $stage = Join-Path $out "zip-$arch"
    Copy-Item -LiteralPath (Join-Path $out "publish-$arch") -Destination $stage -Recurse
    Copy-Item -LiteralPath $bootstraps[$arch] -Destination (Join-Path $stage 'HandPeg.exe') -Force
    New-Item -ItemType Directory -Force -Path (Join-Path $stage 'portable') | Out-Null
    $scripts = @(Get-ChildItem -LiteralPath $stage -Recurse -File | Where-Object { $_.Extension -in '.cmd', '.bat', '.ps1' })
    if ($scripts.Count -gt 0) { throw "A script would ship in the $arch zip: $($scripts.Name -join ', ')" }
    $tracing = @(Get-ChildItem -LiteralPath $stage -Recurse -File | Where-Object { $_.Name -in 'preview-trace.flag', 'dev-verbose.flag' })
    if ($tracing.Count -gt 0) { throw "A tracing flag would ship in the $arch zip: $($tracing.Name -join ', ')" }
    $zip = Join-Path $out "HandPeg-$Version-win-$arch-Portable.zip"
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
    Write-Host ('{0}: {1:N2} MB' -f $zip, ((Get-Item -LiteralPath $zip).Length / 1MB))
}

# ----- Installer packages -----
# The publish with the bootstrapper as its HandPeg.exe (HandPeg.dll, its runtimeconfig and deps kept: the bootstrapper runs them).
# Never a portable folder or portable.txt: either makes an installed copy self-contained (AppPaths.FindLocalRoot).
foreach ($pair in @(@{ Arch = 'x64'; Machine = 0x8664 }, @{ Arch = 'arm64'; Machine = 0xAA64 })) {
    $arch = $pair.Arch
    $pack = Join-Path $out "pack-$arch"
    Copy-Item -LiteralPath (Join-Path $out "publish-$arch") -Destination $pack -Recurse
    Copy-Item -LiteralPath $bootstraps[$arch] -Destination (Join-Path $pack 'HandPeg.exe') -Force
    if ((Test-Path -LiteralPath (Join-Path $pack 'portable')) -or (Test-Path -LiteralPath (Join-Path $pack 'portable.txt'))) { throw "pack-$arch would install as a portable copy" }
    foreach ($file in 'HandPeg.dll', 'HandPeg.runtimeconfig.json', 'HandPeg.deps.json', 'Velopack.dll') {
        if (-not (Test-Path -LiteralPath (Join-Path $pack $file))) { throw "pack-$arch lacks $file" }
    }
    $header = PeHeader (Join-Path $pack 'HandPeg.exe')
    if ($header.Clr -or $header.Machine -ne $pair.Machine -or $header.Subsystem -ne 2) { throw "pack-$arch's HandPeg.exe is not the native bootstrapper of its processor" }

    # HandPeg.dll must ask for the .NET major the bootstrapper looks for (10): a framework of another major would never be found.
    $config = Get-Content -LiteralPath (Join-Path $pack 'HandPeg.runtimeconfig.json') -Raw | ConvertFrom-Json
    $frameworks = @(@($config.runtimeOptions.frameworks) + @($config.runtimeOptions.framework) | Where-Object { $null -ne $_ })
    if ($frameworks.Count -eq 0 -or @($frameworks | Where-Object { -not ([string]$_.version).StartsWith('10.') }).Count -gt 0) {
        throw "pack-$arch's HandPeg.runtimeconfig.json does not ask for .NET 10: $(@($frameworks | ForEach-Object { '{0} {1}' -f $_.name, $_.version }) -join ', ')"
    }
}

# Removes Velopack's duplicate *-Portable.zip, legacy Squirrel RELEASES*, and CLI upload metadata assets.*.json,
# then renames Setup executables to the uniform HandPeg-<Version>-win-<arch>-Setup.exe convention while keeping
# the four Velopack auto-update feed files intact (releases.win*.json, *-full.nupkg).
function Finalize-VelopackAssets([string]$velopackDir, [string]$ver) {
    if (-not (Test-Path -LiteralPath $velopackDir)) {
        throw "Velopack output folder not found: $velopackDir"
    }
    foreach ($item in @(Get-ChildItem -LiteralPath $velopackDir -File -ErrorAction SilentlyContinue)) {
        if ($item.Name -like '*-Portable.zip' -or $item.Name -ceq 'RELEASES' -or $item.Name -clike 'RELEASES-*' -or $item.Name -like 'assets.*.json') {
            Remove-Item -LiteralPath $item.FullName -Force
        }
    }
    $renames = @(
        @{ Source = 'HandPeg-win-Setup.exe'; Target = "HandPeg-$ver-win-x64-Setup.exe" },
        @{ Source = 'HandPeg-win-arm64-Setup.exe'; Target = "HandPeg-$ver-win-arm64-Setup.exe" }
    )
    foreach ($pair in $renames) {
        $src = Join-Path $velopackDir $pair.Source
        $dst = Join-Path $velopackDir $pair.Target
        if (-not (Test-Path -LiteralPath $src)) {
            throw "Expected Velopack installer $($pair.Source) in $velopackDir"
        }
        if (Test-Path -LiteralPath $dst) { Remove-Item -LiteralPath $dst -Force }
        Move-Item -LiteralPath $src -Destination $dst -Force
    }
}

# Strict final GitHub release asset manifest check: exactly 4 user-facing downloads (2 portable zips in $releaseDir +
# 2 renamed Setup executables in velopack\) and 4 Velopack auto-update files (2 releases.*.json + 2 *-full.nupkg in
# velopack\), with zero duplicates, legacy RELEASES files, or unexpected archives.
function Assert-ReleaseAssetManifest([string]$releaseDir, [string]$ver) {
    $velopackDir = Join-Path $releaseDir 'velopack'
    if (-not (Test-Path -LiteralPath $velopackDir)) {
        throw "Asset manifest check failed: missing velopack folder ($velopackDir)"
    }
    $velopackDirs = @(Get-ChildItem -LiteralPath $velopackDir -Directory)
    if ($velopackDirs.Count -gt 0) {
        throw "Asset manifest check failed: unexpected subdirectories in velopack\: $(($velopackDirs | ForEach-Object { $_.Name }) -join ', ')"
    }

    $expectedRootPortables = @(
        "HandPeg-$ver-win-x64-Portable.zip",
        "HandPeg-$ver-win-arm64-Portable.zip"
    )
    $allowedRootMeta = @('release.txt', 'release-notes.md')
    $expectedRootFiles = @($expectedRootPortables + $allowedRootMeta)
    $actualRootFiles = @(Get-ChildItem -LiteralPath $releaseDir -File | ForEach-Object { $_.Name })

    $missingRoot = @($expectedRootPortables | Where-Object { $name = $_; -not (@($actualRootFiles | Where-Object { $_ -ceq $name }).Count -gt 0) })
    $unexpectedRoot = @($actualRootFiles | Where-Object { $name = $_; -not (@($expectedRootFiles | Where-Object { $_ -ceq $name }).Count -gt 0) })
    if ($missingRoot.Count -gt 0 -or $unexpectedRoot.Count -gt 0) {
        throw ("Asset manifest check failed in {0}: missing [{1}], unexpected [{2}]" -f $releaseDir, ($missingRoot -join ', '), ($unexpectedRoot -join ', '))
    }

    $expectedSetups = @(
        "HandPeg-$ver-win-x64-Setup.exe",
        "HandPeg-$ver-win-arm64-Setup.exe"
    )
    $expectedFeeds = @(
        'releases.win.json',
        'releases.win-arm64.json',
        "HandPeg-$ver-full.nupkg",
        "HandPeg-$ver-win-arm64-full.nupkg"
    )
    $expectedVelopack = @($expectedSetups + $expectedFeeds)
    $actualVelopack = @(Get-ChildItem -LiteralPath $velopackDir -File | ForEach-Object { $_.Name })

    $missingVelopack = @($expectedVelopack | Where-Object { $name = $_; -not (@($actualVelopack | Where-Object { $_ -ceq $name }).Count -gt 0) })
    $unexpectedVelopack = @($actualVelopack | Where-Object { $name = $_; -not (@($expectedVelopack | Where-Object { $_ -ceq $name }).Count -gt 0) })
    if ($missingVelopack.Count -gt 0 -or $unexpectedVelopack.Count -gt 0) {
        throw ("Asset manifest check failed in velopack\: missing [{0}], unexpected [{1}]" -f ($missingVelopack -join ', '), ($unexpectedVelopack -join ', '))
    }

    $userDownloads = @(
        (Join-Path $releaseDir $expectedRootPortables[0]),
        (Join-Path $releaseDir $expectedRootPortables[1]),
        (Join-Path $velopackDir $expectedSetups[0]),
        (Join-Path $velopackDir $expectedSetups[1])
    )
    $updateFiles = @($expectedFeeds | ForEach-Object { Join-Path $velopackDir $_ })
    $allAssets = @($userDownloads + $updateFiles)
    if ($userDownloads.Count -ne 4 -or $updateFiles.Count -ne 4 -or $allAssets.Count -ne 8) {
        throw "Asset manifest check failed: expected 4 user downloads + 4 Velopack update files (8 total), got $($userDownloads.Count) + $($updateFiles.Count)"
    }
    foreach ($assetPath in $allAssets) {
        if ((Get-Item -LiteralPath $assetPath).Length -le 0) {
            throw "Asset manifest check failed: empty release asset $assetPath"
        }
    }

    foreach ($feed in @(
        @{ Json = 'releases.win.json'; Package = "HandPeg-$ver-full.nupkg" },
        @{ Json = 'releases.win-arm64.json'; Package = "HandPeg-$ver-win-arm64-full.nupkg" }
    )) {
        $feedPath = Join-Path $velopackDir $feed.Json
        $parsed = Get-Content -LiteralPath $feedPath -Raw | ConvertFrom-Json
        $assets = @($parsed.Assets | Where-Object { $null -ne $_ })
        $matched = @($assets | Where-Object { $_.FileName -ceq $feed.Package -and ([string]$_.Version) -ceq $ver })
        if ($matched.Count -ne 1) {
            throw ("Asset manifest check failed: {0} must reference {1} (version {2}), found [{3}]" -f $feed.Json, $feed.Package, $ver, (($assets | ForEach-Object { "$($_.FileName)@$($_.Version)" }) -join ', '))
        }
    }

    return , $allAssets
}

# The installers and update feeds (Velopack), one channel per processor, into one folder.
# --noPortable suppresses Velopack's duplicate *-Portable.zip (HandPeg's own zips above carry the empty portable\ folder).
$velopackDir = Join-Path $out 'velopack'
foreach ($pack in @(@{ Rid = 'win-x64'; Channel = 'win'; Dir = 'pack-x64' }, @{ Rid = 'win-arm64'; Channel = 'win-arm64'; Dir = 'pack-arm64' })) {
    $vpkArguments = @('pack', '--packId', 'HandPeg', '--packVersion', $Version, '--packDir', (Join-Path $out $pack.Dir), '--mainExe', 'HandPeg.exe',
                      '--packTitle', 'HandPeg', '--packAuthors', 'gitclanged', '--runtime', $pack.Rid, '--channel', $pack.Channel,
                      '--noPortable', '--outputDir', $velopackDir)
    if ($SkipVeloAppCheck) { $vpkArguments += '--skipVeloAppCheck' }
    Run $vpk $vpkArguments
}

# Each full package's app folder, as Setup installs it: the native bootstrapper of its processor as HandPeg.exe, HandPeg.dll beside it,
# the thumbnail handler alone in shell\, and no portable folder or portable.txt.
$check = Join-Path $out 'check'
New-Item -ItemType Directory -Force -Path $check | Out-Null
$packages = @(Get-ChildItem -LiteralPath $velopackDir -Filter "HandPeg-$Version*-full.nupkg")
if ($packages.Count -ne 2) { throw "Expected two full packages of $Version, found $($packages.Count): $($packages.Name -join ', ')" }
foreach ($package in $packages) {
    $machine = if ($package.Name -like '*-win-arm64-full.nupkg') { 0xAA64 } else { 0x8664 }
    $exe = Join-Path $check ($package.BaseName + '-HandPeg.exe')
    $archive = [IO.Compression.ZipFile]::OpenRead($package.FullName)
    try {
        $names = @($archive.Entries | ForEach-Object { $_.FullName })
        if (@($names | Where-Object { $_ -like 'lib/app/portable/*' -or $_ -eq 'lib/app/portable.txt' }).Count -gt 0) { throw "$($package.Name) would install as a portable copy" }
        if ($names -notcontains 'lib/app/HandPeg.dll') { throw "$($package.Name) has no lib/app/HandPeg.dll" }
        if ($names -notcontains 'lib/app/shell/HandPeg.ShellThumbnails.dll' -or @($names | Where-Object { $_ -like 'lib/app/shell/*' }).Count -ne 1) {
            throw "$($package.Name) should carry lib/app/shell/HandPeg.ShellThumbnails.dll alone in shell: $(@($names | Where-Object { $_ -like 'lib/app/shell/*' }) -join ', ')"
        }
        $entry = $archive.GetEntry('lib/app/HandPeg.exe')
        if ($null -eq $entry) { throw "$($package.Name) has no lib/app/HandPeg.exe" }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $exe, $true)
    }
    finally { $archive.Dispose() }
    $header = PeHeader $exe
    if ($header.Clr -or $header.Machine -ne $machine -or $header.Subsystem -ne 2) {
        throw ('{0}: lib/app/HandPeg.exe is not the native bootstrapper (machine 0x{1:X4}, subsystem {2}, .NET header {3})' -f $package.Name, $header.Machine, $header.Subsystem, $header.Clr)
    }
    Write-Host ('{0}: lib/app/HandPeg.exe native, machine 0x{1:X4}' -f $package.Name, $header.Machine)
}
Remove-Item -LiteralPath $check -Recurse -Force

# Clean Velopack's directory, rename Setup executables uniformly, and verify the exact 4+4 release asset manifest.
Finalize-VelopackAssets $velopackDir $Version
$verifiedAssets = Assert-ReleaseAssetManifest $out $Version

Write-Host "Verified release asset manifest ($($verifiedAssets.Count) files: 4 user downloads + 4 Velopack update files):"
foreach ($asset in $verifiedAssets) {
    $item = Get-Item -LiteralPath $asset
    Write-Host ('  {0} ({1:N0} bytes)' -f $item.Name, $item.Length)
}
Write-Host "Release $Version of $head in $out ($testNote); notes in release-notes.md"
Write-Host "Nothing was tagged, pushed or published: make the GitHub release by hand once this build has passed its soak."
if ($sandbox) { Write-Host "WARNING: built in a branch sandbox ($repo): a local check, not for publishing" }
