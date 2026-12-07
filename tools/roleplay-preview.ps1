<#
Takes offscreen screenshots of the launcher in every Roleplay state, without opening a visible window or touching real settings.
Each case runs the built launcher with its own scratch Co-op data folder (FORCEBOND_DATA_DIR) and Roleplay folder (FORCEBOND_RP_ROOT), so no real settings or installs are read or written. Steam's registry entry is read, never written.
The launcher draws itself to a bitmap while placed off screen and never takes focus.

Usage (build the launcher and the Roleplay.Tests project first, in Release):
  powershell -NoProfile -File tools/roleplay-preview.ps1 -Out local-tests/results [-Dotnet10 E:\dotnet10] [-DotnetX86 E:\dotnet10-x86]
#>
param(
  [string]$Out = "local-tests/results",
  [string]$Dotnet10 = "E:\dotnet10",
  [string]$DotnetX86 = "E:\dotnet10-x86"
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$launcher = Join-Path $repo "Launcher\bin\Release\net10.0-windows\ForceBond.exe"
$tests = Join-Path $repo "Tests\Roleplay.Tests\bin\Release\net10.0-windows\Roleplay.Tests.exe"
$out = [IO.Path]::GetFullPath((Join-Path $repo $Out)); New-Item -ItemType Directory -Force $out | Out-Null
$work = Join-Path $env:TEMP ("rp-preview-" + [guid]::NewGuid().ToString("N")); New-Item -ItemType Directory -Force $work | Out-Null

# Fake game folders (empty stand-in files only) and a test feed with a throw-away key.
function New-Game($dir, $exe) { New-Item -ItemType Directory -Force $dir | Out-Null; foreach ($f in $exe, 'chitin.key', 'dialog.tlk') { Set-Content (Join-Path $dir $f) 'x' } }
New-Game "$work\k1" 'swkotor.exe'; New-Game "$work\k2" 'swkotor2.exe'
$pkg = "$work\pkg"; New-Item -ItemType Directory -Force "$pkg\modroot" | Out-Null
Set-Content "$pkg\OdysseyMP.exe" 'x'; Set-Content "$pkg\shaderpack.erf" 'x'; Set-Content "$pkg\modroot\mod.json" '{}'
$feed = "$work\feed"
$env:DOTNET_ROOT = $Dotnet10
& $tests make-feed $pkg $feed 0.1.0 | Out-Null
$pub = [string](Get-Content "$feed\test-public-key.pem" -Raw)
$source = "$work\source.json"
@{ Product='roleplay'; ManifestUrl='https://example.invalid/roleplay-manifest.json'; PublicKeyPem=$pub; Server='137.23.12.47:28100' } | ConvertTo-Json | Set-Content $source

$both = "k1=$work\k1;k2=$work\k2"
$cases = @(
  @{ n='01-story';                 tab='story';    lang='en' },
  @{ n='02-story-plus';            tab='story+';   lang='en' },
  @{ n='03-roleplay-no-feed-yet';  tab='roleplay'; lang='en'; games=$both; nosource=$true },
  @{ n='04-roleplay-install';      tab='roleplay'; lang='en'; games=$both },
  @{ n='05-roleplay-no-kotor1';    tab='roleplay'; lang='en'; games="k2=$work\k2" },
  @{ n='06-roleplay-no-kotor2';    tab='roleplay'; lang='en'; games="k1=$work\k1" },
  @{ n='07-roleplay-no-games';     tab='roleplay'; lang='en'; games='none' },
  @{ n='08-roleplay-installing';   tab='roleplay'; lang='en'; games=$both; state='installing' },
  @{ n='09-roleplay-ready';        tab='roleplay'; lang='en'; games=$both; installed=$true },
  @{ n='10-roleplay-ready-ukrainian'; tab='roleplay'; lang='uk'; games=$both; installed=$true },
  @{ n='11-roleplay-ready-russian';   tab='roleplay'; lang='ru'; games=$both; installed=$true },
  @{ n='12-roleplay-settings';     tab='roleplay'; lang='en'; games=$both; installed=$true; window='roleplay-settings' }
)
foreach ($c in $cases) {
  $local = "$work\local-$($c.n)"; $rp = "$local\ForceBond-Roleplay"; $coop = "$local\KOTOR2_Coop"
  New-Item -ItemType Directory -Force $rp, $coop | Out-Null
  Set-Content "$coop\forcebond_user.ini" "Language=$($c.lang)`nMode=$(if ($c.tab -eq 'story+') { 'story+' } else { 'story' })"
  if ($c.tab -eq 'roleplay') { '{"Selected":true}' | Set-Content "$rp\roleplay-settings.json" }
  $env:FORCEBOND_DATA_DIR = $coop; $env:FORCEBOND_RP_ROOT = $rp
  Remove-Item Env:FORCEBOND_RP_SOURCE, Env:FORCEBOND_RP_TEST_GAMES, Env:FORCEBOND_RP_PREVIEW_STATE -ErrorAction SilentlyContinue
  if (-not $c.nosource) { $env:FORCEBOND_RP_SOURCE = $source }
  if ($c.ContainsKey('games')) { $env:FORCEBOND_RP_TEST_GAMES = $c.games }
  if ($c.state) { $env:FORCEBOND_RP_PREVIEW_STATE = $c.state }
  if ($c.installed) { $env:DOTNET_ROOT = $Dotnet10; & $tests install $rp $feed "$feed\test-public-key.pem" | Out-Null }
  $png = Join-Path $out "$($c.n).png"
  $arg = if ($c.window) { "--preview-$($c.window)" } else { "--preview-launcher" }
  $env:DOTNET_ROOT = $DotnetX86; $env:DOTNET_ROOT_X86 = $DotnetX86
  $p = Start-Process $launcher -ArgumentList $arg, "`"$png`"" -PassThru -WindowStyle Hidden
  try { $p.PriorityClass = 'Idle'; $p.ProcessorAffinity = 0x3F } catch { }
  if (-not $p.WaitForExit(60000)) { $p.Kill(); Write-Host "TIMEOUT $($c.n)" } else { Write-Host "$($c.n): exit $($p.ExitCode), $(Test-Path $png)" }
}
Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
