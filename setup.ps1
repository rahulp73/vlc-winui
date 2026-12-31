$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path

# 1. Ensure the shallow VideoLAN VLC submodule is initialized (for official icons)
$VlcIconDir = Join-Path $Root "external\vlc\share\icons\256x256"
if (-not (Test-Path (Join-Path $VlcIconDir "vlc.png"))) {
    Write-Host "==> Initializing external/vlc submodule (shallow)..."
    & git -C $Root submodule update --init --depth 1 external/vlc
    if ($LASTEXITCODE -ne 0) { throw "Failed to initialize external/vlc submodule ($LASTEXITCODE)" }
}

# 2. Install portable .NET 8 SDK locally (zero PATH or registry changes)
$DotnetDir = Join-Path $Root ".dotnet"
$Dotnet = Join-Path $DotnetDir "dotnet.exe"
if (-not (Test-Path $Dotnet)) {
    $ToolsDir = Join-Path $Root "tools"
    New-Item -ItemType Directory -Force $ToolsDir | Out-Null
    $Installer = Join-Path $ToolsDir "dotnet-install.ps1"
    if (-not (Test-Path $Installer)) {
        Write-Host "==> Downloading dotnet-install.ps1..."
        Invoke-WebRequest -Uri "https://dot.net/v1/dotnet-install.ps1" -OutFile $Installer
    }
    Write-Host "==> Installing portable .NET SDK 8.0.428 into .dotnet\..."
    & powershell -NoProfile -ExecutionPolicy Bypass -File $Installer -Version "8.0.428" -InstallDir $DotnetDir -NoPath
    if ($LASTEXITCODE -ne 0) { throw "dotnet-install.ps1 failed ($LASTEXITCODE)" }
}

# 3. Restore pinned NuGet dependencies into portable .nuget\
$env:DOTNET_ROOT          = $DotnetDir
$env:PATH                 = "$DotnetDir;$env:PATH"
$env:NUGET_PACKAGES       = Join-Path $Root ".nuget"
$env:DOTNET_CLI_HOME      = Join-Path $Root ".dotnet_home"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"

New-Item -ItemType Directory -Force $env:NUGET_PACKAGES, $env:DOTNET_CLI_HOME | Out-Null

Write-Host "==> Restoring NuGet packages (WindowsAppSDK, LibVLCSharp.WinUI, LibVLC)..."
& $Dotnet restore (Join-Path $Root "VlcWinUI.csproj") -r win-x64
if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed ($LASTEXITCODE)" }

Write-Host "==> Setup complete! Run .\build.ps1 to build."
