#define AppName "LaunchLess"
#ifndef AppVersion
#error "Run packaging/windows/build-installer.ps1 to provide the current project version."
#endif
#define AppExeName "LaunchLess.exe"
#ifndef PublishDir
#error "Run packaging/windows/build-installer.ps1 to provide the isolated publish directory."
#endif
#ifndef InstallerDir
#error "Run packaging/windows/build-installer.ps1 to provide the isolated installer directory."
#endif
#ifndef AppVersionNumeric
#error "Run packaging/windows/build-installer.ps1 to provide the numeric file version."
#endif

[Setup]
AppId={{9841D004-8E6A-42B8-BDEC-16654FC2E70A}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=LaunchLess
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#InstallerDir}
OutputBaseFilename=LaunchLess-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName={#AppName} {#AppVersion}
UninstallDisplayIcon={app}\{#AppExeName}
VersionInfoVersion={#AppVersionNumeric}
VersionInfoProductVersion={#AppVersionNumeric}
CloseApplications=force
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "Crear un acceso directo en el escritorio"; GroupDescription: "Accesos directos:"; Flags: unchecked

[InstallDelete]
Type: files; Name: "{app}\engines\sources\*.zip"
Type: files; Name: "{app}\LauncherLess.exe"
Type: files; Name: "{app}\launcherless.ico"
Type: files; Name: "{autoprograms}\LauncherLess.lnk"
Type: files; Name: "{autodesktop}\LauncherLess.lnk"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\src\LaunchLess.Core\Assets\Brand\launchless.ico"; DestDir: "{app}"; Flags: ignoreversion

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "LaunchLess"; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "LauncherLess"; Flags: uninsdeletevalue

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\launchless.ico"; IconIndex: 0
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\launchless.ico"; IconIndex: 0; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Iniciar LaunchLess"; Flags: postinstall nowait skipifsilent
