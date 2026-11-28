# Release gate (Pass 6.0C): a public release ships no CorridorKey code, model, download or branding until Corridor grants permission.
# Release builds pass IncludeCorridorKey=false (build\HandPeg.Common.props also defaults it so outside Debug and Preview), which compiles
# out src\Compositor\CorridorKey and tools\AiWorker\CorridorKeyHandler.cs. This checks the built files themselves:
#   - no file or folder whose name contains "corridor" (any case) anywhere under each folder;
#   - none of HandPeg's own files (HandPeg*) and no .json, .xml, .txt, .config or .flag file holding "corridor" (any case) as ASCII / UTF-8
#     or UTF-16LE text (assembly metadata and string literals, BAML, deps and runtime config).
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\CorridorKeyGate.ps1 -Folder <folder>[;<another folder>]
#
# Exit 0 with one line per folder when clean; otherwise it throws (exit 1) naming every offending file.
param([Parameter(Mandatory = $true)][string[]]$Folder)
$ErrorActionPreference = 'Stop'

$needle = 'corridor'
$latin1 = [Text.Encoding]::GetEncoding(28591)
$folders = @($Folder | ForEach-Object { $_ -split ';' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
if ($folders.Count -eq 0) { throw 'CorridorKeyGate: no folder given' }

# The name as single-byte text (ASCII, UTF-8) or as UTF-16LE at either byte alignment.
function Holds([byte[]]$bytes) {
    if ($latin1.GetString($bytes).IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
    foreach ($start in 0, 1) {
        if ($bytes.Length - $start -lt 2) { continue }
        if ([Text.Encoding]::Unicode.GetString($bytes, $start, $bytes.Length - $start).IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
    }
    return $false
}

$failures = @()
foreach ($root in $folders) {
    if (-not (Test-Path -LiteralPath $root -PathType Container)) { throw "CorridorKeyGate: $root is not a folder" }
    $full = (Resolve-Path -LiteralPath $root).Path
    $items = @(Get-ChildItem -LiteralPath $full -Recurse -Force)
    $failures += @($items | Where-Object { $_.Name.IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -ge 0 } | ForEach-Object { "$($_.FullName) (name)" })
    $files = @($items | Where-Object { -not $_.PSIsContainer })
    $own = @($files | Where-Object { $_.Name -like 'HandPeg*' -or $_.Extension -in '.json', '.xml', '.txt', '.config', '.flag' })
    foreach ($file in $own) {
        if (Holds ([IO.File]::ReadAllBytes($file.FullName))) { $failures += "$($file.FullName) (content)" }
    }
    Write-Host ('CorridorKeyGate: {0}: {1} files, {2} of them scanned' -f $full, $files.Count, $own.Count)
}

if ($failures.Count -gt 0) { throw ("CorridorKey would ship:`n" + ($failures -join "`n")) }
Write-Host 'CorridorKeyGate: OK (no CorridorKey name, code or branding)'
