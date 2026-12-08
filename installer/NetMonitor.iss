; Inno Setup script for NetMonitor. Build with scripts\build-installer.ps1
; (it publishes the app first, then compiles this file into dist\NetMonitor-Setup-<version>.exe).

#define AppName "NetMonitor"
#define AppExe "NetMonitor.App.exe"
#define TaskName "NetMonitor Collector"
#define PublishDir AddBackslash(SourcePath) + "..\publish"
#define AppVersion GetVersionNumbersString(PublishDir + "\" + AppExe)

[Setup]
AppId={{7F3C2A9E-5B1D-4E8A-9C2F-1D6B8E4A3F10}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=NetMonitor
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; The collector needs a SYSTEM scheduled task, so installing needs admin rights.
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\dist
OutputBaseFilename=NetMonitor-Setup-{#AppVersion}
SetupIconFile=..\src\NetMonitor.App\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes

[Tasks]
Name: "startup"; Description: "Start NetMonitor with Windows (in the tray)"; GroupDescription: "Startup:"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; Excludes: "*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "register-task.ps1"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
; 1. Register and start the background collector (runs as SYSTEM at every boot).
Filename: "powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\register-task.ps1"" -InstallDir ""{app}"""; \
  StatusMsg: "Registering the background collector..."; Flags: runhidden waituntilterminated
; 2. Add the app to Windows startup for the user who ran Setup (not the admin account).
Filename: "{app}\{#AppExe}"; Parameters: "--enable-startup"; Tasks: startup; \
  Flags: runasoriginaluser waituntilterminated
; 3. Optional: open the app when Setup finishes.
Filename: "{app}\{#AppExe}"; Description: "Open {#AppName}"; \
  Flags: postinstall nowait skipifsilent runasoriginaluser

[UninstallRun]
Filename: "schtasks.exe"; Parameters: "/End /TN ""{#TaskName}"""; Flags: runhidden waituntilterminated; RunOnceId: "EndTask"
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""{#TaskName}"" /F"; Flags: runhidden waituntilterminated; RunOnceId: "DeleteTask"
Filename: "taskkill.exe"; Parameters: "/F /IM NetMonitor.Collector.exe /IM {#AppExe}"; Flags: runhidden waituntilterminated; RunOnceId: "KillProcesses"
Filename: "{app}\{#AppExe}"; Parameters: "--disable-startup"; Flags: waituntilterminated; RunOnceId: "RemoveStartup"

[Code]
procedure StopRunningCopies();
var
  ResultCode: Integer;
begin
  Exec('schtasks.exe', '/End /TN "{#TaskName}"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/F /IM NetMonitor.Collector.exe /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(1000);
end;

// Before copying files: stop an older version that is running, so its files can be replaced.
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningCopies();
  Result := '';
end;

// After uninstalling: offer to delete the usage history too.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usPostUninstall) and not UninstallSilent() then
    if MsgBox('Also delete your network usage history?' + #13#10 + ExpandConstant('{commonappdata}\NetMonitor'),
              mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(ExpandConstant('{commonappdata}\NetMonitor'), True, True, True);
end;
