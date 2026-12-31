param(
    [string]$Version = "1.0.0"
)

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

# 1. Regenerate Assets\ from external/vlc submodule
function Write-PngAsIco([string]$PngPath, [string]$IcoPath) {
    [byte[]]$png = [System.IO.File]::ReadAllBytes($PngPath)
    [byte[]]$hdr = New-Object byte[] 22
    $hdr[2] = 1
    $hdr[4] = 1
    $hdr[10] = 1
    $hdr[12] = 32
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
Copy-Item (Join-Path $VlcIconDir "vlc.png") (Join-Path $AssetsDir "vlc_cone.png") -Force
Copy-Item (Join-Path $VlcIconDir "vlc-xmas.png") (Join-Path $AssetsDir "vlc_xmas.png") -Force
Write-PngAsIco (Join-Path $AssetsDir "vlc_cone.png") (Join-Path $AssetsDir "vlc_cone.ico")
Write-PngAsIco (Join-Path $AssetsDir "vlc_xmas.png") (Join-Path $AssetsDir "vlc_xmas.ico")

function Add-BlankCursorResource([string]$ExePath) {
    if (-not ("BlankCurInjector" -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class BlankCurInjector {
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr BeginUpdateResource(string pFileName, bool bDeleteExistingResources);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool UpdateResource(IntPtr hUpdate, IntPtr lpType, IntPtr lpName, ushort wLanguage, byte[] lpData, uint cbData);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool EndUpdateResource(IntPtr hUpdate, bool fDiscard);

    public static void Inject(string exePath) {
        byte[] cur = new byte[308];
        BitConverter.GetBytes((uint)40).CopyTo(cur, 4);
        BitConverter.GetBytes(32).CopyTo(cur, 8);
        BitConverter.GetBytes(64).CopyTo(cur, 12);
        BitConverter.GetBytes((ushort)1).CopyTo(cur, 16);
        BitConverter.GetBytes((ushort)1).CopyTo(cur, 18);
        BitConverter.GetBytes((uint)256).CopyTo(cur, 24);
        cur[48] = 0xFF; cur[49] = 0xFF; cur[50] = 0xFF;
        for (int i = 180; i < 308; i++) cur[i] = 0xFF;

        byte[] grp = new byte[20];
        BitConverter.GetBytes((ushort)2).CopyTo(grp, 2);
        BitConverter.GetBytes((ushort)1).CopyTo(grp, 4);
        BitConverter.GetBytes((ushort)32).CopyTo(grp, 6);
        BitConverter.GetBytes((ushort)64).CopyTo(grp, 8);
        BitConverter.GetBytes((ushort)1).CopyTo(grp, 10);
        BitConverter.GetBytes((ushort)1).CopyTo(grp, 12);
        BitConverter.GetBytes((uint)308).CopyTo(grp, 14);
        BitConverter.GetBytes((ushort)1).CopyTo(grp, 18);

        IntPtr h = BeginUpdateResource(exePath, false);
        if (h == IntPtr.Zero) throw new InvalidOperationException("BeginUpdateResource failed: " + Marshal.GetLastWin32Error());
        bool ok1 = UpdateResource(h, (IntPtr)1, (IntPtr)1, 0, cur, (uint)cur.Length);
        bool ok2 = UpdateResource(h, (IntPtr)12, (IntPtr)101, 0, grp, (uint)grp.Length);
        bool ok3 = EndUpdateResource(h, !(ok1 && ok2));
        if (!(ok1 && ok2 && ok3)) throw new InvalidOperationException("UpdateResource failed: " + Marshal.GetLastWin32Error());
    }
}
"@
    }
    [BlankCurInjector]::Inject($ExePath)
}

Remove-Item (Join-Path $Root "obj\app.res"), (Join-Path $Root "obj\app.rc"), (Join-Path $Root "obj\blank.cur") -Force -ErrorAction SilentlyContinue

# 2. Clean Release publish to obj\publish_release
$PubDir = Join-Path $Root "obj\publish_release"
if (Test-Path $PubDir) { Remove-Item $PubDir -Recurse -Force }
New-Item -ItemType Directory -Force $PubDir | Out-Null

Write-Host "==> Publishing VlcWinUI $Version (Release | win-x64 | self-contained)..."
& $Dotnet publish (Join-Path $Root "VlcWinUI.csproj") -c Release -r win-x64 --no-restore --self-contained true -p:Version=$Version -o $PubDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

Add-BlankCursorResource (Join-Path $PubDir "VlcWinUI.exe")

# 3. Merge resources.pri (incl. LibVLCSharp.pri!) into Release output
$MakePri = Join-Path $Root ".nuget\microsoft.windows.sdk.buildtools\10.0.26100.1742\bin\10.0.26100.0\x64\makepri.exe"
if (-not (Test-Path $MakePri)) { throw "makepri.exe not found at $MakePri" }

$ReleaseBin = Join-Path $Root "bin\Release\net8.0-windows10.0.19041.0\win-x64"
$Stage = Join-Path $Root "obj\pri_stage_release"
if (Test-Path $Stage) { Remove-Item $Stage -Recurse -Force }
New-Item -ItemType Directory -Force $Stage | Out-Null
# dotnet publish omits generated .xbf files when EnableCoreMrtTooling=false — grab them from Release bin
Copy-Item (Join-Path $ReleaseBin "App.xbf") $Stage -Force
Copy-Item (Join-Path $ReleaseBin "MainWindow.xbf") $Stage -Force
Copy-Item (Join-Path $ReleaseBin "App.xbf") $PubDir -Force
Copy-Item (Join-Path $ReleaseBin "MainWindow.xbf") $PubDir -Force
Copy-Item (Join-Path $PubDir "Assets") (Join-Path $Stage "Assets") -Recurse -Force
Copy-Item (Join-Path $PubDir "Microsoft.UI.pri") $Stage -Force
Copy-Item (Join-Path $PubDir "Microsoft.UI.Xaml.Controls.pri") $Stage -Force

$LibVlcPri = Join-Path $Root ".nuget\libvlcsharp.winui\3.10.2\lib\net8.0-windows10.0.19041\LibVLCSharp.pri"
if (-not (Test-Path $LibVlcPri)) { throw "LibVLCSharp.pri not found at $LibVlcPri" }
Copy-Item $LibVlcPri $Stage -Force
Copy-Item $LibVlcPri $PubDir -Force

$PriCfg = Join-Path $Root "obj\priconfig_release.xml"
$PriOut = Join-Path $PubDir "resources.pri"
Write-Host "==> Generating merged Release resources.pri (incl. LibVLCSharp.pri)..."
& $MakePri createconfig /cf $PriCfg /dq en-US /pv 10.0.0 /o | Out-Null
& $MakePri new /pr $Stage /cf $PriCfg /of $PriOut /in VlcWinUI /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw "makepri.exe failed ($LASTEXITCODE)" }

# Strip debug symbols & any stray runtime files
Get-ChildItem -Path $PubDir -Recurse -Include "*.pdb","recent.txt","settings.txt","*.log" | Remove-Item -Force -ErrorAction SilentlyContinue

# 4. Ensure portable Inno Setup compiler (Tools.InnoSetup 6.7.3)
$InnoDir = Join-Path $Root "tools\inno"
$Iscc = $null
if (Test-Path $InnoDir) {
    $Iscc = Get-ChildItem -Path $InnoDir -Filter "ISCC.exe" -Recurse | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $Iscc) {
    $ZipPath = Join-Path $Root "tools\tools.innosetup.6.7.3.zip"
    New-Item -ItemType Directory -Force $InnoDir | Out-Null
    Write-Host "==> Downloading portable Tools.InnoSetup 6.7.3..."
    Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/tools.innosetup/6.7.3/tools.innosetup.6.7.3.nupkg" -OutFile $ZipPath
    Expand-Archive -Path $ZipPath -DestinationPath $InnoDir -Force
    Remove-Item $ZipPath -Force
    $Iscc = Get-ChildItem -Path $InnoDir -Filter "ISCC.exe" -Recurse | Select-Object -First 1 -ExpandProperty FullName
    if (-not $Iscc) { throw "ISCC.exe not found after extracting Tools.InnoSetup" }
}

# 5. Compile Setup.exe
$DistDir = Join-Path $Root "dist"
New-Item -ItemType Directory -Force $DistDir | Out-Null
Write-Host "==> Compiling installer with Inno Setup ($Iscc)..."
& $Iscc "/DMyAppVersion=$Version" (Join-Path $Root "installer.iss")
if ($LASTEXITCODE -ne 0) { throw "ISCC.exe failed ($LASTEXITCODE)" }

$OutExe = Join-Path $DistDir "VLC-WinUI-$Version-Setup.exe"
$SizeMb = [math]::Round((Get-Item $OutExe).Length / 1MB, 1)
Write-Host "==> Installer ready: $OutExe ($SizeMb MB)"
