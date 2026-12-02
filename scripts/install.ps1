<#
.SYNOPSIS
    One-step installer for costats (per-user).

.DESCRIPTION
    Downloads costats.App.exe (x64) from the latest release to
    %LOCALAPPDATA%\costats\app, and creates a Start Menu shortcut.

.PARAMETER InstallDir
    Custom installation directory (defaults to %LOCALAPPDATA%\costats\app).

.PARAMETER SkipShortcut
    Skip creating the Start Menu shortcut.

.EXAMPLE
    .\install.ps1

.EXAMPLE
    .\install.ps1 -InstallDir "D:\Apps\costats" -SkipShortcut
#>

param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "costats\\app"),
    [switch]$SkipShortcut
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repo = "334456777/costats"
$apiUrl = "https://api.github.com/repos/$repo/releases/latest"

function Get-LatestAssetUrl {
    $headers = @{ "User-Agent" = "costats-installer" }
    $release = Invoke-RestMethod -Uri $apiUrl -Headers $headers
    # Releases hold one file: the x64 costats.App.exe.
    $asset = @($release.assets) | Where-Object { $_.name -ieq "costats.App.exe" } | Select-Object -First 1
    if (-not $asset) {
        throw "The latest release has no costats.App.exe."
    }

    return $asset.browser_download_url
}

function New-StartMenuShortcut {
    param([string]$TargetPath)
    $startMenu = Join-Path $env:APPDATA "Microsoft\\Windows\\Start Menu\\Programs"
    $shortcutPath = Join-Path $startMenu "costats.lnk"
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $TargetPath
    $shortcut.WorkingDirectory = Split-Path $TargetPath
    $shortcut.Save()
}

function Test-DesktopRuntime {
    # costats is framework-dependent: it needs Microsoft.WindowsDesktop.App 10.x (x64; Arm64 PCs run it emulated).
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnet) { return $false }
    return [bool](& $dotnet.Source --list-runtimes 2>$null | Select-String '^Microsoft\.WindowsDesktop\.App 10\.')
}

Write-Host "Installing costats..." -ForegroundColor Cyan
if (-not (Test-DesktopRuntime)) {
    Write-Host "The .NET 10 Desktop Runtime is not installed. costats needs it to start:" -ForegroundColor Yellow
    Write-Host "  https://dotnet.microsoft.com/download/dotnet/10.0 (Windows Desktop Runtime)" -ForegroundColor Yellow
}
Write-Host "Install directory: $InstallDir" -ForegroundColor Gray

$downloadUrl = Get-LatestAssetUrl
$exePath = Join-Path $InstallDir "costats.App.exe"

if (Test-Path $InstallDir) {
    Remove-Item -Recurse -Force $InstallDir
}

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Write-Host "Downloading latest release..." -ForegroundColor Yellow
Invoke-WebRequest -Uri $downloadUrl -OutFile $exePath

if (-not $SkipShortcut) {
    New-StartMenuShortcut -TargetPath $exePath
    Write-Host "Start Menu shortcut created." -ForegroundColor Green
}

Write-Host "Done. Launching costats..." -ForegroundColor Green
Start-Process -FilePath $exePath
