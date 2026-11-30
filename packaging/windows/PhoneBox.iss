; KIRO for Windows: a per-user installer (no administrator needed) built by tools/make-windows-installer.ps1.
;
; It installs into %LOCALAPPDATA%\KIRO\app, the folder the agent's own updater and scripts\install.ps1 use
; (AppPaths.InstallDir), so a copy installed here updates itself from the GitHub release like any other install. The folder
; is fixed on purpose (no folder page): the updater only replaces an agent that runs from it.
; Settings (%APPDATA%\KIRO) and the log are kept when KIRO is uninstalled, as scripts\uninstall.ps1 does without -Purge.
;
; Needs Inno Setup 6.3 or later (ArchitecturesAllowed=x64compatible). Defines passed with /D:
;   AppVersion     the release version, e.g. 0.9.28
;   SourceExe      the published KIROAgent.exe (signed, when the release signs it)
;   SourceNotices  THIRD-PARTY-NOTICES.txt
;   OutDir         where PhoneBox-<version>-win-x64-setup.exe is written

#ifndef AppVersion
  #error Pass /DAppVersion=x.y.z
#endif
#ifndef SourceExe
  #error Pass /DSourceExe=path\to\KIROAgent.exe
#endif
#ifndef SourceNotices
  #error Pass /DSourceNotices=path\to\THIRD-PARTY-NOTICES.txt
#endif
#ifndef OutDir
  #define OutDir "."
#endif

[Setup]
; never change: it is how a later installer recognises (and upgrades) this one
AppId={{88F51A82-132F-4DB0-9CA5-CFC4F4E2BB0D}
AppName=KIRO
AppVersion={#AppVersion}
AppVerName=KIRO {#AppVersion}
AppPublisher=KIRO
AppPublisherURL=https://github.com/ersinkoc/phonebox
AppSupportURL=https://github.com/ersinkoc/phonebox/issues
AppUpdatesURL=https://github.com/ersinkoc/phonebox/releases
DefaultDirName={localappdata}\KIRO\app
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutDir}
OutputBaseFilename=PhoneBox-{#AppVersion}-win-x64-setup
SetupIconFile=..\..\agent\PhoneBox.Agent\phonebox.ico
UninstallDisplayIcon={app}\KIROAgent.exe
UninstallDisplayName=KIRO
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; the agent is stopped by hand (see [Code]); the Restart Manager would ask the user to close it
; Setup restores the last install's tasks over /TASKS, so a task could never be unticked from the command line
UsePreviousTasks=no
CloseApplications=no
RestartApplications=no

[Tasks]
Name: "autostart"; Description: "Start KIRO with Windows"; Flags: unchecked

[Files]
Source: "{#SourceExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceNotices}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
; the same shortcuts scripts\install.ps1 and the tray menu make, so they recognise each other
Name: "{userprograms}\KIRO"; Filename: "{app}\KIROAgent.exe"; WorkingDir: "{app}"; Comment: "KIRO agent"
Name: "{userstartup}\KIRO"; Filename: "{app}\KIROAgent.exe"; WorkingDir: "{app}"; Comment: "KIRO agent"; Tasks: autostart

[Run]
Filename: "{app}\KIROAgent.exe"; WorkingDir: "{app}"; Description: "Start KIRO now"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; the whole app folder is ours: what the updater leaves behind (*.old, downloads) goes too
Type: filesandordirs; Name: "{app}"
; also the Start-with-Windows shortcut the tray menu may have added after install
Type: files; Name: "{userstartup}\KIRO.lnk"

[Code]
procedure StopAgent;
var
  Code: Integer;
begin
  { a running agent holds KIROAgent.exe; 128 means it was not running, which is fine }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM KIROAgent.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  // /DIR could point the app folder anywhere, and uninstalling deletes it: only the folder the agent updates itself in is accepted
  if CompareText(ExpandConstant('{app}'), ExpandConstant('{localappdata}\KIRO\app')) <> 0 then
  begin
    Result := 'KIRO installs only into ' + ExpandConstant('{localappdata}\KIRO\app') + ' (the folder it updates itself in).';
    Exit;
  end;
  StopAgent;
  Result := '';
end;

var
  AutostartPreselected: Boolean;

procedure CurPageChanged(CurPageID: Integer);
begin
  { a Start-with-Windows shortcut that is already there (made by the installer or by the tray menu) keeps its box ticked, once.
    Not in a silent run: Setup passes the tasks page there too, and this would undo an explicit /TASKS=!autostart }
  if (CurPageID = wpSelectTasks) and not AutostartPreselected and not WizardSilent then
  begin
    AutostartPreselected := True;
    if FileExists(ExpandConstant('{userstartup}\KIRO.lnk')) then WizardSelectTasks('autostart');
  end;
end;

function KeepAutostart: Boolean;
begin
  // A silent install with neither /TASKS nor /MERGETASKS says nothing about it, so a shortcut that is already there stays.
  // Otherwise the box in the wizard (ticked from the start when the shortcut exists, see CurPageChanged) or the switch decides.
  if WizardSilent and (ExpandConstant('{param:TASKS|}') = '') and (ExpandConstant('{param:MERGETASKS|}') = '') then Result := True
  else Result := WizardIsTaskSelected('autostart');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  // installing with "Start KIRO with Windows" unticked leaves no Startup shortcut, so unticking it on an upgrade turns it off
  if CurStep = ssInstall then
  begin
    Log('autostart kept: ' + IntToStr(Ord(KeepAutostart)) + ', task selected: ' + IntToStr(Ord(WizardIsTaskSelected('autostart'))));
    if not KeepAutostart then DeleteFile(ExpandConstant('{userstartup}\KIRO.lnk'));
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then StopAgent;
end;
