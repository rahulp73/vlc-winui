#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

[Setup]
AppId={{B8F7C4D2-3E49-4F92-8A15-6D1C2E9A4B73}
AppName=VLC WinUI
AppVersion={#MyAppVersion}
AppVerName=VLC WinUI {#MyAppVersion}
AppPublisher=Rahul
DefaultDirName={autopf}\VLC WinUI
DefaultGroupName=VLC WinUI
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
UsePreviousTasks=yes
DisableDirPage=auto
; Per-user install by default (%LOCALAPPDATA%\Programs\VLC WinUI) — no admin prompt & keeps portable settings.txt/recent.txt writable
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=Assets\vlc_cone.ico
UninstallDisplayIcon={app}\VlcWinUI.exe
UninstallDisplayName=VLC WinUI
OutputDir=dist
OutputBaseFilename=VLC-WinUI-{#MyAppVersion}-Setup
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
ChangesAssociations=yes
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "openwith"; Description: "Add VLC WinUI to Windows ""Open with"" for video and audio files"; GroupDescription: "File integration:"

[Files]
; Always update app binaries, compiled XAML, and merged PRI resources
Source: "obj\publish_release\VlcWinUI.*"; DestDir: "{app}"; Flags: ignoreversion
Source: "obj\publish_release\App.xbf"; DestDir: "{app}"; Flags: ignoreversion
Source: "obj\publish_release\MainWindow.xbf"; DestDir: "{app}"; Flags: ignoreversion
Source: "obj\publish_release\resources.pri"; DestDir: "{app}"; Flags: ignoreversion
; Add new runtime/plugin files and only overwrite existing ones if newer (preserves user settings.txt/recent.txt/resume.txt/subtitles/)
Source: "obj\publish_release\*"; DestDir: "{app}"; Excludes: "VlcWinUI.*,App.xbf,MainWindow.xbf,resources.pri"; Flags: comparetimestamp recursesubdirs createallsubdirs

[Icons]
Name: "{group}\VLC WinUI"; Filename: "{app}\VlcWinUI.exe"
Name: "{group}\Uninstall VLC WinUI"; Filename: "{uninstallexe}"
Name: "{autodesktop}\VLC WinUI"; Filename: "{app}\VlcWinUI.exe"; Tasks: desktopicon

[Registry]
; Safe per-user "Open With" registration (never overrides the user's default player)
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "VLC WinUI"; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\DefaultIcon"; ValueType: string; ValueData: "{app}\VlcWinUI.exe,0"; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\shell\open\command"; ValueType: string; ValueData: """{app}\VlcWinUI.exe"" ""%1"""; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\SupportedTypes"; ValueType: string; ValueName: ".mp4"; ValueData: ""; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\SupportedTypes"; ValueType: string; ValueName: ".mkv"; ValueData: ""; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\SupportedTypes"; ValueType: string; ValueName: ".avi"; ValueData: ""; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\SupportedTypes"; ValueType: string; ValueName: ".mov"; ValueData: ""; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\SupportedTypes"; ValueType: string; ValueName: ".wmv"; ValueData: ""; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\SupportedTypes"; ValueType: string; ValueName: ".webm"; ValueData: ""; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\SupportedTypes"; ValueType: string; ValueName: ".m4v"; ValueData: ""; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\SupportedTypes"; ValueType: string; ValueName: ".mp3"; ValueData: ""; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\SupportedTypes"; ValueType: string; ValueName: ".flac"; ValueData: ""; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\SupportedTypes"; ValueType: string; ValueName: ".wav"; ValueData: ""; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\SupportedTypes"; ValueType: string; ValueName: ".ogg"; ValueData: ""; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\SupportedTypes"; ValueType: string; ValueName: ".opus"; ValueData: ""; Flags: uninsdeletekey; Tasks: openwith
Root: HKA; Subkey: "Software\Classes\Applications\VlcWinUI.exe\SupportedTypes"; ValueType: string; ValueName: ".m4a"; ValueData: ""; Flags: uninsdeletekey; Tasks: openwith

[Run]
Filename: "{app}\VlcWinUI.exe"; Description: "{cm:LaunchProgram,VLC WinUI}"; Flags: nowait postinstall skipifsilent
