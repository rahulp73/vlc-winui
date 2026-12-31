$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$env:DOTNET_ROOT          = Join-Path $Root ".dotnet"
$env:PATH                 = "$env:DOTNET_ROOT;$env:PATH"
$env:NUGET_PACKAGES       = Join-Path $Root ".nuget"
$env:DOTNET_CLI_HOME      = Join-Path $Root ".dotnet_home"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"

$Dotnet = Join-Path $env:DOTNET_ROOT "dotnet.exe"
if (-not (Test-Path $Dotnet)) {
    throw "Portable .NET SDK not found at $Dotnet. Run .\setup.ps1 first."
}

# Populate Assets\ from the external/vlc git submodule (no VideoLAN binaries stored in this repo)
function Write-PngAsIco([string]$PngPath, [string]$IcoPath) {
    [byte[]]$png = [System.IO.File]::ReadAllBytes($PngPath)
    [byte[]]$hdr = New-Object byte[] 22
    $hdr[2] = 1   # type: ICO
    $hdr[4] = 1   # 1 image entry
    $hdr[10] = 1  # planes
    $hdr[12] = 32 # bpp
    [System.BitConverter]::GetBytes([uint32]$png.Length).CopyTo($hdr, 14)
    [System.BitConverter]::GetBytes([uint32]22).CopyTo($hdr, 18)
    $out = New-Object byte[] (22 + $png.Length)
    [System.Buffer]::BlockCopy($hdr, 0, $out, 0, 22)
    [System.Buffer]::BlockCopy($png, 0, $out, 22, $png.Length)
    [System.IO.File]::WriteAllBytes($IcoPath, $out)
}

$VlcIconDir = Join-Path $Root "external\vlc\share\icons\256x256"
$AssetsDir = Join-Path $Root "Assets"
if (-not (Test-Path (Join-Path $VlcIconDir "vlc.png")) -or -not (Test-Path (Join-Path $VlcIconDir "vlc-xmas.png"))) {
    throw "VLC icons missing at $VlcIconDir. Run: git submodule update --init --depth 1"
}
New-Item -ItemType Directory -Force $AssetsDir | Out-Null
$ConePng = Join-Path $AssetsDir "vlc_cone.png"
$XmasPng = Join-Path $AssetsDir "vlc_xmas.png"
Copy-Item (Join-Path $VlcIconDir "vlc.png") $ConePng -Force
Copy-Item (Join-Path $VlcIconDir "vlc-xmas.png") $XmasPng -Force
Write-PngAsIco $ConePng (Join-Path $AssetsDir "vlc_cone.ico")
Write-PngAsIco $XmasPng (Join-Path $AssetsDir "vlc_xmas.ico")

Write-Host "==> Building VlcWinUI (Debug | win-x64 | unpackaged)..."
& $Dotnet build (Join-Path $Root "VlcWinUI.csproj") -c Debug -r win-x64 --no-restore
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed ($LASTEXITCODE)" }

$OutDir = Join-Path $Root "bin\Debug\net8.0-windows10.0.19041.0\win-x64"
$MakePri = Join-Path $Root ".nuget\microsoft.windows.sdk.buildtools\10.0.26100.1742\bin\10.0.26100.0\x64\makepri.exe"
if (Test-Path $MakePri) {
    $Stage = Join-Path $Root "obj\pri_stage"
    if (Test-Path $Stage) { Remove-Item $Stage -Recurse -Force }
    New-Item -ItemType Directory -Force $Stage | Out-Null
    Copy-Item (Join-Path $OutDir "App.xbf") $Stage -Force
    Copy-Item (Join-Path $OutDir "MainWindow.xbf") $Stage -Force
    Copy-Item (Join-Path $OutDir "Assets") (Join-Path $Stage "Assets") -Recurse -Force
    Copy-Item (Join-Path $OutDir "Microsoft.UI.pri") $Stage -Force
    Copy-Item (Join-Path $OutDir "Microsoft.UI.Xaml.Controls.pri") $Stage -Force

    # Critical: include LibVLCSharp.pri so VideoView's SwapChainPanel ControlTemplate loads!
    $LibVlcPri = Join-Path $Root ".nuget\libvlcsharp.winui\3.10.2\lib\net8.0-windows10.0.19041\LibVLCSharp.pri"
    if (Test-Path $LibVlcPri) {
        Copy-Item $LibVlcPri $Stage -Force
        Copy-Item $LibVlcPri $OutDir -Force
    }

    $PriCfg = Join-Path $Root "obj\priconfig.xml"
    $PriOut = Join-Path $OutDir "resources.pri"
    Write-Host "==> Generating merged resources.pri (incl. LibVLCSharp.pri)..."
    & $MakePri createconfig /cf $PriCfg /dq en-US /pv 10.0.0 /o | Out-Null
    & $MakePri new /pr $Stage /cf $PriCfg /of $PriOut /in VlcWinUI /o | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "makepri.exe failed ($LASTEXITCODE)" }
}

Write-Host "==> Build complete! Launch with: .\run.ps1"
