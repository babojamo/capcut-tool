#ifndef PortableDir
  #error PortableDir must point to a completed Publish-Portable.ps1 output folder.
#endif
#ifndef InstallerOutput
  #define InstallerOutput "..\artifacts\installer"
#endif

#define AppName "Narravo Studio"
#define AppVersion "1.0.0"
#define AppPublisher "Narravo Studio"

[Setup]
AppId={{B8E77E32-4D38-4D2C-9E31-0CB91E693F66}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={localappdata}\Programs\Narravo Studio
DefaultGroupName={#AppName}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#InstallerOutput}
OutputBaseFilename=NarravoStudio-Setup-x64
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
Uninstallable=yes
CloseApplications=yes
RestartApplications=no

[Dirs]
; The local database, projects, credentials, settings, and generated results live here.
; Deliberately retain the directory and its contents when the application is uninstalled.
Name: "{localappdata}\NarravoStudio"; Flags: uninsneveruninstall

[Files]
Source: "{#PortableDir}\*"; DestDir: "{app}"; Excludes: "libvlc\win-x86\*"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Narravo Studio"; Filename: "{app}\NarravoStudio.Desktop.exe"
Name: "{autodesktop}\Narravo Studio"; Filename: "{app}\NarravoStudio.Desktop.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Run]
Filename: "{app}\NarravoStudio.Desktop.exe"; Description: "Launch Narravo Studio"; Flags: postinstall nowait skipifsilent
