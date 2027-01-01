#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

#ifndef SourceDir
  #define SourceDir "..\artifacts\Flowpull-v1.0.0-win-x64-standalone"
#endif

#ifndef OutputDir
  #define OutputDir "..\artifacts"
#endif

#ifndef OutputBaseFilename
  #define OutputBaseFilename "Flowpull-v1.0.0-win-x64-standalone-setup"
#endif

#ifndef EditionLabel
  #define EditionLabel "Standalone"
#endif

#ifndef RepoRoot
  #define RepoRoot ".."
#endif

[Setup]
AppId={{8F6C2C4A-9B3E-4C1D-8E5F-2A7D9B4C6E10}}
AppName=Flowpull
AppVersion={#AppVersion}
AppVerName=Flowpull {#AppVersion}
AppPublisher=S.M.M.MAHMOODI
AppPublisherURL=https://github.com/S-M-M-Mahmoodi/Flowpull
AppSupportURL=https://github.com/S-M-M-Mahmoodi/Flowpull
DefaultDirName={autopf}\Flowpull
DefaultGroupName=Flowpull
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
LicenseFile={#RepoRoot}\LICENSE
SetupIconFile={#RepoRoot}\src\Flowpull.App\Assets\Flowpull.ico
UninstallDisplayIcon={app}\Flowpull.exe
UninstallDisplayName=Flowpull
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter=Flowpull.exe,Flowpull.NativeHost.exe
RestartApplications=no
AppMutex=Local\Flowpull.SingleInstance.v1
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
VersionInfoVersion={#AppVersion}.0
VersionInfoCompany=S.M.M.MAHMOODI
VersionInfoDescription=Flowpull Download Manager Setup ({#EditionLabel})

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "Start Flowpull minimized with Windows"; GroupDescription: "Startup:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Flowpull"; Filename: "{app}\Flowpull.exe"
Name: "{autodesktop}\Flowpull"; Filename: "{app}\Flowpull.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Flowpull"; ValueData: """{app}\Flowpull.exe"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\Flowpull.exe"; Description: "{cm:LaunchProgram,Flowpull}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Flowpull');
  end;
end;
