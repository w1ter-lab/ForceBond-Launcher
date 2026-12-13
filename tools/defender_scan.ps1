<#
Scans files or folders with Windows Defender's command-line scanner, without
removing anything it finds, and prints one result line per path.

Usage: powershell -NoProfile -File tools/defender_scan.ps1 <path> [<path> ...]

Exit 0 indicates successful scans with no reported threats. Exit 2 means
Defender reported a threat or could not complete remediation. Exit 1 indicates
an unavailable scanner, missing path, or another scan error. A local scan can
differ from the verdict on a published download.
#>
param([Parameter(Mandatory = $true, ValueFromRemainingArguments = $true)][string[]]$Paths)
$scanner = Join-Path $env:ProgramFiles 'Windows Defender\MpCmdRun.exe'
$platform = Join-Path $env:ProgramData 'Microsoft\Windows Defender\Platform'
$current = Get-ChildItem -LiteralPath $platform -Directory -ErrorAction SilentlyContinue |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'MpCmdRun.exe') -PathType Leaf } |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if ($current) { $scanner = Join-Path $current.FullName 'MpCmdRun.exe' }
if (-not (Test-Path -LiteralPath $scanner -PathType Leaf)) { Write-Error 'MpCmdRun.exe was not found'; exit 1 }
$found = $false
$failed = $false
foreach ($path in $Paths) {
    # Real-time protection may already have quarantined a detected file.
    if (-not (Test-Path -LiteralPath $path)) { $failed = $true; Write-Output "MISSING $path (deleted or quarantined?)"; continue }
    $full = (Resolve-Path -LiteralPath $path).Path
    $output = & $scanner -Scan -ScanType 3 -File $full -DisableRemediation 2>&1 | Out-String
    $code = $LASTEXITCODE
    if ($code -eq 2) { $found = $true; Write-Output "DEFENDER FLAG  $full"; Write-Output $output.Trim() }
    elseif ($code -eq 0) { Write-Output "clean   $full" }
    else { $failed = $true; Write-Output "ERROR   $full (MpCmdRun exit $code)"; Write-Output $output.Trim() }
}
if ($found) { exit 2 }
if ($failed) { exit 1 }
