# install.ps1 over an installed tman.exe that runs, which Windows does not let anybody overwrite. Nothing is downloaded: the two commands that
# would are replaced here. For a CI machine: install.ps1 also puts the folder on the user's PATH.
#   installer.ps1 <this build's tman.exe>
param([Parameter(Mandatory)][string]$Build)
$ErrorActionPreference = 'Stop'
$Build = (Resolve-Path $Build).Path
$dir = Join-Path $env:TEMP "tman-installer-$([guid]::NewGuid().ToString('N'))"
$env:TMAN_HOME = Join-Path $dir 'home'
$env:TMAN_INSTALL_DIR = Join-Path $dir 'bin'
$env:TMAN_VERSION = 'v0.0.0'
New-Item -ItemType Directory -Force $env:TMAN_HOME, $env:TMAN_INSTALL_DIR | Out-Null
$script:Release = $Build
function Invoke-WebRequest { param($Uri, $OutFile)
    $at = New-Item -ItemType Directory -Force (Join-Path $dir "release-$([guid]::NewGuid().ToString('N'))")
    Copy-Item $script:Release (Join-Path $at 'tman.exe')
    Compress-Archive -Path (Join-Path $at 'tman.exe') -DestinationPath $OutFile
}
function Check($ok, $what) { if (-not $ok) { throw "FAIL: $what" }; Write-Host "PASS: $what" }
$installer = Join-Path $PSScriptRoot '..\..\install.ps1'
$at = Join-Path $env:TMAN_INSTALL_DIR 'tman.exe'

# where.exe starts, and is no tman
function Refused { try { . $installer | Out-Null; $false } catch { "$_" -like '*not installed*' } }
$script:Release = Join-Path $env:SystemRoot 'System32\where.exe'
Check (Refused) 'a release that does not work is refused where nothing is installed'
Check (-not (Test-Path $at)) 'and leaves nothing there'

$script:Release = $Build
. $installer
Check (Test-Path $at) 'a first install'
$run = Start-Process $at -ArgumentList 'run', '--no-queue', '--name', 'across', '--', 'ping', '-n', '40', '127.0.0.1' -PassThru -WindowStyle Hidden
$null = $run.Handle   # without it the exit code is not kept
for ($i = 0; $i -lt 50 -and -not ((& $at list) -match 'across'); $i++) { Start-Sleep -Milliseconds 200 }
Check ((& $at list) -match 'across') 'a run is under way'

. $installer
Check (-not $run.HasExited) 'an install over the running tman.exe, which goes on'
Check (Test-Path (Join-Path $env:TMAN_INSTALL_DIR 'tman.previous.exe')) 'the one before it is kept'
$before = (Get-FileHash $at).Hash

$script:Release = Join-Path $env:SystemRoot 'System32\where.exe'
Check (Refused) 'a release that does not work is refused'
Check ((Get-FileHash $at).Hash -eq $before) 'and nothing is changed'

Check ($run.WaitForExit(90000) -and $run.ExitCode -eq 0) 'the run that was under way ended by itself'
# a failed check has thrown; without this the refused install's exit code is the script's
exit 0
