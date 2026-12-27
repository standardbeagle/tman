# tman installer: irm https://raw.githubusercontent.com/standardbeagle/tman/main/install.ps1 | iex
$ErrorActionPreference = 'Stop'

# what a program prints, or nothing when it is not there, does not start or fails; a function, so that the setting ends with it
function Get-Answer([string]$Program, [string[]]$Ask) {
    $ErrorActionPreference = 'Continue'
    try {
        $said = & $Program @Ask 2> $null
        if ($LASTEXITCODE -eq 0) { "$said" }
    } catch { }
}

$Repo = 'standardbeagle/tman'
$Dest = if ($env:TMAN_INSTALL_DIR) { $env:TMAN_INSTALL_DIR } else { Join-Path $env:LOCALAPPDATA 'Programs\tman' }

$arch = switch ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture) {
    'X64'   { 'x64' }
    'Arm64' { 'arm64' }
    default { throw "tman: unsupported architecture $_" }
}
$Asset = "tman-win-$arch.zip"

$Version = $env:TMAN_VERSION
if (-not $Version) {
    $Version = (Invoke-RestMethod "https://api.github.com/repos/$Repo/releases/latest").tag_name
}
if (-not $Version.StartsWith('v')) { $Version = "v$Version" }

$Url = "https://github.com/$Repo/releases/download/$Version/$Asset"
Write-Host "tman: downloading $Url"

$Tmp = New-Item -ItemType Directory -Force -Path (Join-Path $env:TEMP "tman-install-$([guid]::NewGuid().ToString('N'))")
try {
    $ZipPath = Join-Path $Tmp $Asset
    Invoke-WebRequest -Uri $Url -OutFile $ZipPath
    Expand-Archive -Path $ZipPath -DestinationPath $Tmp -Force

    $New = Join-Path $Tmp 'tman.exe'
    $At = Join-Path $Dest 'tman.exe'
    if ("$(Get-Answer $New '--version')" -notlike 'tman *') { throw "tman: not installed: the tman of $Version does not run here" }

    New-Item -ItemType Directory -Force -Path $Dest | Out-Null
    # runs go on through an install (tman help swap): the new tman is checked against the live store, and the old one put back when it fails.
    # The installed tman does it where it can, since a download that does not work cannot be trusted to say so; else the new one; and where
    # neither has `swap` yet, it is a rename: Windows does not overwrite a program that runs, but renames it
    $By = @($At, $New) | Where-Object { Get-Answer $_ @('swap', '--oldest-shared') } | Select-Object -First 1
    if ($By) {
        & $By swap $New --at $At
        if ($LASTEXITCODE -ne 0) { throw "tman: not installed (exit $LASTEXITCODE)" }
    } else {
        $Aside = Join-Path $Dest "tman.aside-$([guid]::NewGuid().ToString('N')).exe"
        if (Test-Path $At) { Move-Item $At $Aside }
        try { Copy-Item $New $At }
        catch {
            if (Test-Path $Aside) { Move-Item -Force $Aside $At }
            throw
        }
        Get-ChildItem $Dest -Filter 'tman.aside-*.exe' | Remove-Item -Force -ErrorAction SilentlyContinue
    }
    Write-Host "tman: installed $Version to $Dest\tman.exe"
} finally {
    Remove-Item -Recurse -Force $Tmp
}

$UserPath = [Environment]::GetEnvironmentVariable('Path', 'User')
if ($UserPath -notlike "*$Dest*") {
    [Environment]::SetEnvironmentVariable('Path', "$UserPath;$Dest", 'User')
    Write-Host "tman: added $Dest to your user PATH (restart your shell)"
}
