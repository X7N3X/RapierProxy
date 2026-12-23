#ifndef AppVersion
  #define AppVersion "0.7.1"
#endif

[Setup]
AppId=su.rapier.proxy
AppName=RapierProxy
AppVersion={#AppVersion}
AppPublisher=Rapier
DefaultDirName={autopf}\RapierProxy
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
WizardStyle=modern
SetupIconFile=rapier.ico
UninstallDisplayIcon={app}\RapierProxy.exe
OutputDir=..\dist
OutputBaseFilename=RapierProxy-{#AppVersion}-Setup-x64
Compression=lzma2/fast
SolidCompression=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\dist\windows-x64-{#AppVersion}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\RapierProxy"; Filename: "{app}\RapierProxy.exe"
Name: "{autodesktop}\RapierProxy"; Filename: "{app}\RapierProxy.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\RapierProxy.exe"; Description: "{cm:LaunchProgram,RapierProxy}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Command: String;
  Key: String;
begin
  Key := 'Software\Microsoft\Windows\CurrentVersion\Run';
  if Step = usUninstall then
    if RegQueryStringValue(HKCU, Key, 'RapierProxy', Command) then
      if CompareText(Command, '"' + ExpandConstant('{app}\RapierProxy.exe') + '" --startup') = 0 then
        RegDeleteValue(HKCU, Key, 'RapierProxy');
end;
