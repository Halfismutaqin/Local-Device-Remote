; Inno Setup 6 Script (Optional Enterprise Alternative)
; Build payload first with: installer\Build-Release.ps1 -SkipInstallerExe -SkipMsix
; Then compile with: iscc.exe installer\LDR-Setup.iss

#define MyAppName "LDR (Local Device Remote)"
#define MyAppShortName "LDR"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "LDR Team"
#define MyAppExeName "LDR.exe"

[Setup]
AppId={{8F54A3E9-4B3C-489F-9B61-7A60D8E92D11}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppShortName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=LDR-Setup-Inno-{#MyAppVersion}-win-x64
SetupIconFile=..\src\RemoteDesk.App\Assets\ldr.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &Desktop shortcut"; GroupDescription: "Additional options:"
Name: "startupicon"; Description: "Start LDR automatically with Windows (Host ready)"; GroupDescription: "Additional options:"; Flags: unchecked

[Files]
Source: "..\dist\LDR-{#MyAppVersion}-win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppShortName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "LDR_LocalDeviceRemote"; ValueData: """{app}\{#MyAppExeName}"""; Flags: uninsdeletevalue; Tasks: startupicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "netsh.exe"; Parameters: "advfirewall firewall delete rule name=""LDR (Local Device Remote) - UDP Discovery"""; Flags: runhidden waituntilterminated; RunOnceId: "DelFwUdp"; Check: IsAdminInstallMode
Filename: "netsh.exe"; Parameters: "advfirewall firewall delete rule name=""LDR (Local Device Remote) - TCP Remote Control"""; Flags: runhidden waituntilterminated; RunOnceId: "DelFwTcp"; Check: IsAdminInstallMode
