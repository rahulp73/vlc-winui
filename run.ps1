$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Exe = Join-Path $Root "bin\x64\Debug\net8.0-windows10.0.19041.0\win-x64\VlcWinUI.exe"
if (-not (Test-Path $Exe)) {
    $Exe = Join-Path $Root "bin\Debug\net8.0-windows10.0.19041.0\win-x64\VlcWinUI.exe"
}
if (-not (Test-Path $Exe)) {
    throw "VlcWinUI.exe not found. Run .\build.ps1 first."
}
Start-Process -FilePath $Exe -WorkingDirectory (Split-Path -Parent $Exe)
