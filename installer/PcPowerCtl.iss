; PC Power Ctl setup (Inno Setup 6), after Gloam's. package.ps1 compiles it:
;
;   ISCC.exe /DVersion=X.Y.Z /DSourceDir=<staged package> /O<output dir> installer\PcPowerCtl.iss
;
; It installs for the whole machine, with administrator rights (Windows asks), into
; C:\Program Files\PcPowerCtl, where only administrators can change the files, and registers the
; PcPowerCtl Windows service (PcPowerCtl.Service.exe, LocalSystem, started at boot), which holds the
; settings and runs the profiles' commands, elevated or not. The window (PcPowerCtl.exe) runs as the
; user and talks to it. The setup adds a "PC Power Ctl" Start menu shortcut and an entry in
; Settings > Apps > Installed apps. Running a newer setup updates that same folder in place, so the
; shortcut, a taskbar pin and the Start with Windows registration (an HKCU Run value pointing at
; PcPowerCtl.exe) never need repointing.
;
; "Check for updates" in the window downloads the release's setup and runs it with
;   /SILENT /SUPPRESSMSGBOXES /NORESTART /relaunch=1
; and exits. The setup asks Windows for administrator rights, waits for the windows to let go of
; their single-instance mutexes and for the service to stop (its process holds a mutex too), replaces
; the files, starts the service, and starts the window again in the tray (--background), as the user
; rather than elevated: /relaunch=1 says to, because by the time the setup looks, the window that
; asked may already be gone. See UpdateService.
;
; The unins000.exe the setup leaves beside PcPowerCtl.exe is how the app tells an installation from a dev
; run (UpdateService.IsInstallation): only an installation updates itself or takes over the Start
; with Windows registration.
;
; The service hears UPS Tools' announcements (UpsListener) on UDP port 47870 once a sharing code is
; entered. The setup adds an inbound Windows Firewall rule for that: that program and port only, and
; only from the local network.
;
; Uninstalling stops and removes the service and its firewall rule, and deletes the installed files, the shortcut, and the
; Start with Windows registration when it points into the installation. %ProgramData%\PcPowerCtl
; (settings, scripts, the service's log) and %LOCALAPPDATA%\PcPowerCtl (the window's log) stay.
;
; Keep this file ASCII.

#ifndef Version
  #error Pass the version: /DVersion=X.Y.Z
#endif
#ifndef SourceDir
  #error Pass the staged package: /DSourceDir=<folder holding PcPowerCtl.exe>
#endif

#define RepoUrl "https://github.com/dkozlov-ua/pc-power-ctl"

[Setup]
; Identifies the installation across versions: never change it.
AppId={{0F0282CB-F7F6-4839-BEE3-3A57C4117F45}
AppName=PC Power Ctl
AppVersion={#Version}
AppVerName=PC Power Ctl {#Version}
AppPublisher=Dmytro Kozlov
AppCopyright=Copyright (c) Dmytro Kozlov
AppPublisherURL={#RepoUrl}
AppSupportURL={#RepoUrl}/issues
AppUpdatesURL={#RepoUrl}/releases
VersionInfoVersion={#Version}
VersionInfoProductName=PC Power Ctl

; For the whole machine: {autopf} is Program Files here, which only administrators can change.
PrivilegesRequired=admin
DefaultDirName={autopf}\PcPowerCtl
DisableDirPage=yes
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0

; The windows and the service are waited for by [Code] below, through their own mutexes, rather than
; closed by Restart Manager: the windows exit through their own Exit (or the update flow), the
; service through the Service Control Manager.
CloseApplications=no
RestartApplications=no

WizardStyle=modern
SetupIconFile=..\src\PcPowerCtl\app.ico
UninstallDisplayIcon={app}\PcPowerCtl.exe
UninstallDisplayName=PC Power Ctl
OutputBaseFilename=PcPowerCtl-{#Version}-setup
Compression=lzma2/max
SolidCompression=yes

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\PC Power Ctl"; Filename: "{app}\PcPowerCtl.exe"; Comment: "Power profiles that switch with the power source"

[Run]
; An update from the app, or a setup run over a running app: start it again, in the tray, as the user.
Filename: "{app}\PcPowerCtl.exe"; Parameters: "--background"; Check: ShouldRelaunch; Flags: nowait runasoriginaluser
Filename: "{app}\PcPowerCtl.exe"; Description: "Start PC Power Ctl"; Check: not ShouldRelaunch; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
const
  { Program.cs: held for the whole life of the tray, and of the administrator window. }
  InstanceMutex = 'Local\PcPowerCtl-SingleInstance';
  AdminMutex = 'Local\PcPowerCtl-Admin';
  { ServiceProtocol: the service's name, and the mutex its process holds until it exits. }
  ServiceName = 'PcPowerCtl';
  ServiceMutex = 'Global\PcPowerCtl-Service';
  ServiceExe = 'PcPowerCtl.Service.exe';
  { MulticastUpsDiscovery.Port: where UPS Tools announces itself. }
  UpsPort = '47870';
  FirewallRule = 'PC Power Ctl (UPS Tools announcements)';
  { StartupManager: the Start with Windows registration. }
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  RunValue = 'PcPowerCtl';

var
  WasRunning: Boolean;

function ShouldRelaunch: Boolean;
begin
  Result := WasRunning or (ExpandConstant('{param:relaunch|0}') = '1');
end;

{ True once none of Mutexes (comma-separated) is held, polling for up to Seconds. }
function WaitForMutexes(Mutexes: String; Seconds: Integer): Boolean;
var
  I: Integer;
begin
  for I := 1 to Seconds * 4 do
  begin
    if not CheckForMutexes(Mutexes) then
    begin
      Result := True;
      Exit;
    end;
    Sleep(250);
  end;
  Result := not CheckForMutexes(Mutexes);
end;

{ The windows hold their files open while they run. An update from the tray exits right after
  starting a silent setup, so a silent run waits for that; a run by hand asks the user to exit them. }
function AppExited(Silent: Boolean): Boolean;
begin
  if Silent then
  begin
    Result := WaitForMutexes(InstanceMutex + ',' + AdminMutex, 30);
    Exit;
  end;
  Result := WaitForMutexes(InstanceMutex + ',' + AdminMutex, 1);
  while not Result do
  begin
    if MsgBox('PC Power Ctl is running. Exit it (right-click its tray icon, Exit, and close its administrator window), then click Retry.',
              mbError, MB_RETRYCANCEL) <> IDRETRY then
      Exit;
    Result := WaitForMutexes(InstanceMutex + ',' + AdminMutex, 5);
  end;
end;

function Sc(Params: String): Integer;
begin
  if not Exec(ExpandConstant('{sys}\sc.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, Result) then
    Result := -1;
end;

{ Stops the service, if it is installed and running, and waits until its process is gone. }
function StopService: Boolean;
var
  Code: Integer;
begin
  Exec(ExpandConstant('{sys}\net.exe'), 'stop ' + ServiceName, '', SW_HIDE, ewWaitUntilTerminated, Code);
  Result := WaitForMutexes(ServiceMutex, 30);
end;

{ Registers the service (or points it at this installation again) and starts it. }
procedure InstallService;
var
  BinPath: String;
begin
  BinPath := 'binPath= "\"' + ExpandConstant('{app}\') + ServiceExe + '\""';
  { 1060: the service does not exist yet. }
  if Sc('query ' + ServiceName) = 1060 then
    Sc('create ' + ServiceName + ' ' + BinPath + ' start= auto DisplayName= "PC Power Ctl"')
  else
    Sc('config ' + ServiceName + ' ' + BinPath + ' start= auto DisplayName= "PC Power Ctl"');
  Sc('description ' + ServiceName + ' "Runs PC Power Ctl''s power profiles and follows the power source."');
  Sc('failure ' + ServiceName + ' reset= 86400 actions= restart/5000/restart/5000/restart/60000');
  if Sc('start ' + ServiceName) <> 0 then
    Log('The PcPowerCtl service did not start; see %ProgramData%\PcPowerCtl\service.log.');
end;

procedure RemoveFirewallRule;
var
  Code: Integer;
begin
  Exec(ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall delete rule name="' + FirewallRule + '"',
       '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

{ Replaced rather than added to: an update must not leave two. }
procedure InstallFirewallRule;
var
  Code: Integer;
begin
  RemoveFirewallRule;
  if not Exec(ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall add rule name="' + FirewallRule + '"' +
              ' dir=in action=allow protocol=UDP localport=' + UpsPort + ' remoteip=localsubnet' +
              ' program="' + ExpandConstant('{app}\') + ServiceExe + '"',
              '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
    Log('The firewall rule was not added; UPS Tools on other devices will not be heard.');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  WasRunning := CheckForMutexes(InstanceMutex);
  if not AppExited(WizardSilent) then
  begin
    Result := 'PC Power Ctl is still running. Exit it from its tray icon, then run the setup again.';
    Exit;
  end;
  if not StopService then
    Result := 'The PC Power Ctl service did not stop. Restart Windows, then run the setup again.';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    InstallFirewallRule;
    InstallService;
  end;
end;

function InitializeUninstall: Boolean;
begin
  Result := AppExited(UninstallSilent);
end;

{ The service goes before its files; the Start with Windows registration goes with the installation
  it points into, and only then: it may point somewhere else entirely. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Value: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopService;
    Sc('delete ' + ServiceName);
    RemoveFirewallRule;
  end;
  if CurUninstallStep <> usPostUninstall then
    Exit;
  if RegQueryStringValue(HKCU, RunKey, RunValue, Value) and
     (Pos(Lowercase(ExpandConstant('{app}\')), Lowercase(Value)) > 0) then
    RegDeleteValue(HKCU, RunKey, RunValue);
end;
