; Inno Setup script for iPrtSc — per-user installer (no UAC prompt), so the app can
; update itself in the background: it runs this setup with /VERYSILENT /RELAUNCH=1.
; The uninstall entry goes to HKCU, which Windows 11 Settings > Installed apps lists too.
; The published app is self-contained: the .NET 8 runtime is bundled, so the
; target machine does NOT need .NET installed.
;
; Build:  iscc installer\iPrtSc.iss   (run from the repo root)
; Output: installer\Output\iPrtSc-Setup-<version>.exe

#define MyAppName "iPrtSc"
; Version is normally passed in by build-installer.ps1 (read from the .csproj),
; e.g. iscc /DMyAppVersion=0.2.0 ... — this is just the fallback for a bare run.
#ifndef MyAppVersion
  #define MyAppVersion "0.1.0"
#endif
#define MyAppPublisher "Ihor Kaliuzhnyi"
#define MyAppExeName "iPrtSc.exe"
; Path to the self-contained publish output, relative to this .iss file
; (overridable with /DMyAppSource=..., e.g. for test builds).
#ifndef MyAppSource
  #define MyAppSource "..\publish\win-x64"
#endif
; A patch (build-installer.ps1 makes one when it knows the previous release's files):
; /DPatchFrom=<version> /DPatchDeletes=<file> with MyAppSource holding only the files that
; changed. It installs over that version only, so updates download a few MB, not ~80.

[Setup]
; A stable, unique GUID identifies the app across upgrades/uninstalls. Do not change it.
AppId={{8B4A7C2E-1F3D-4A6B-9C8E-2D5F7A0B1C3E}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL=https://github.com/1tsok/iPrtSc
AppSupportURL=https://github.com/1tsok/iPrtSc/issues
AppUpdatesURL=https://github.com/1tsok/iPrtSc/releases
VersionInfoVersion={#MyAppVersion}

; Screen recording (Windows.Graphics.Capture, capture exclusion) needs Windows 10 2004+;
; refuse older systems upfront.
MinVersion=10.0.19041

; A running instance is closed by our own taskkill in [Code] (the app lives in
; the tray with no closable window, so Restart Manager's graceful close never
; works) — skip the confusing "files in use" wizard page entirely.
CloseApplications=no

; Per-user install in %LocalAppData%\Programs\iPrtSc: no admin rights, so updates
; install without a UAC prompt. Up to 1.3.x iPrtSc was installed per-machine in
; Program Files; RemoveMachineInstall (in [Code]) uninstalls that copy once.
PrivilegesRequired=lowest
DefaultDirName={autopf}\{#MyAppName}
; Always the same folder, so a background update never lands next to a custom one
; (and never reuses the old Program Files folder of a per-machine install).
DisableDirPage=yes
UsePreviousAppDir=no
UsedUserAreasWarning=no
DisableProgramGroupPage=yes
DefaultGroupName={#MyAppName}

; Branding / icons.
SetupIconFile=..\src\iPrtSc\Assets\app.ico
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
WizardStyle=modern

; Output.
OutputDir=Output
#ifdef PatchFrom
OutputBaseFilename=iPrtSc-Patch-{#PatchFrom}-to-{#MyAppVersion}
#else
OutputBaseFilename=iPrtSc-Setup-{#MyAppVersion}
#endif
Compression=lzma2/ultra64
SolidCompression=yes

; 64-bit only.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "uk"; MessagesFile: "compiler:Languages\Ukrainian.isl"
Name: "pl"; MessagesFile: "compiler:Languages\Polish.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
#ifdef PatchFrom
; A patch deletes just the files the new version no longer has (the rest stay).
#include PatchDeletes
#else
; Wipe the previous version's files before installing so DLLs/assets that were
; dropped between releases don't accumulate in {app}. Guarded by a check that
; iPrtSc.exe is already there, so a custom folder with unrelated files is safe.
Type: filesandordirs; Name: "{app}\*"; Check: PreviousInstallExists
#endif

[Files]
; Whole self-contained publish folder, recursively.
Source: "{#MyAppSource}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
; Offer to launch right after install (the wizard only; a silent update relaunches in [Code]).
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent

[Registry]
; The wizard language seeds the app's UI language on first run (Localization.ReadInstallerLanguage),
; so a Ukrainian setup produces a Ukrainian app.
Root: HKCU; Subkey: "Software\{#MyAppName}"; ValueType: string; ValueName: "InstallLanguage"; ValueData: "{language}"; Flags: uninsdeletekey

[CustomMessages]
en.DeleteSettings=Do you also want to delete your iPrtSc settings and screenshot history?
uk.DeleteSettings=Видалити також налаштування та історію знімків iPrtSc?
pl.DeleteSettings=Czy chcesz również usunąć ustawienia i historię zrzutów ekranu iPrtSc?
de.DeleteSettings=Möchten Sie auch Ihre iPrtSc-Einstellungen und den Screenshot-Verlauf löschen?
es.DeleteSettings=¿Quieres eliminar también la configuración y el historial de capturas de iPrtSc?
fr.DeleteSettings=Voulez-vous également supprimer vos paramètres et l'historique des captures d'iPrtSc ?
en.OldCopyKept=The previous iPrtSc in Program Files wasn't removed. You can uninstall it in Settings > Apps > Installed apps.
uk.OldCopyKept=Попередню копію iPrtSc у Program Files не видалено. Її можна видалити в Параметрах > Програми > Інстальовані програми.
pl.OldCopyKept=Poprzednia kopia iPrtSc w Program Files nie została usunięta. Możesz ją odinstalować w Ustawieniach > Aplikacje > Zainstalowane aplikacje.
de.OldCopyKept=Die bisherige iPrtSc-Kopie in Program Files wurde nicht entfernt. Sie können sie unter Einstellungen > Apps > Installierte Apps deinstallieren.
es.OldCopyKept=No se quitó la copia anterior de iPrtSc en Program Files. Puedes desinstalarla en Configuración > Aplicaciones > Aplicaciones instaladas.
fr.OldCopyKept=L'ancienne copie d'iPrtSc dans Program Files n'a pas été supprimée. Vous pouvez la désinstaller dans Paramètres > Applications > Applications installées.
en.PatchWrongVersion=This update installs over iPrtSc %1 only. Download the full setup from the iPrtSc releases page.
uk.PatchWrongVersion=Це оновлення встановлюється лише поверх iPrtSc %1. Завантажте повний інсталятор зі сторінки релізів iPrtSc.
pl.PatchWrongVersion=Ta aktualizacja instaluje się tylko na iPrtSc %1. Pobierz pełny instalator ze strony wydań iPrtSc.
de.PatchWrongVersion=Dieses Update lässt sich nur über iPrtSc %1 installieren. Laden Sie das vollständige Setup von der iPrtSc-Release-Seite herunter.
es.PatchWrongVersion=Esta actualización solo se instala sobre iPrtSc %1. Descarga el instalador completo desde la página de versiones de iPrtSc.
fr.PatchWrongVersion=Cette mise à jour s'installe uniquement sur iPrtSc %1. Téléchargez le programme d'installation complet depuis la page des versions d'iPrtSc.
en.UpdatingTo=Updating iPrtSc to %1
uk.UpdatingTo=Оновлення iPrtSc до %1
pl.UpdatingTo=Aktualizowanie iPrtSc do %1
de.UpdatingTo=iPrtSc wird auf %1 aktualisiert
es.UpdatingTo=Actualizando iPrtSc a %1
fr.UpdatingTo=Mise à jour d'iPrtSc vers %1

[Code]
const
  // Must match the single-instance mutex created in App.xaml.cs.
  AppMutexName = 'iPrtSc.SingleInstance';
  // Uninstall entry of the per-machine install (iPrtSc 1.3.x and older), same AppId.
  MachineUninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{8B4A7C2E-1F3D-4A6B-9C8E-2D5F7A0B1C3E}_is1';

var
  // Set in PrepareToInstall; drives the post-upgrade relaunch.
  AppWasRunning: Boolean;
  // The progress plate of an update started by the app (see ShowProgressPlate).
  PlateForm: TSetupForm;
  PlatePercent: TNewStaticText;
  PlateTrack, PlateFill: TPanel;

function CreateRoundRectRgn(X1, Y1, X2, Y2, W, H: Integer): THandle;
  external 'CreateRoundRectRgn@gdi32.dll stdcall';
function SetWindowRgn(Wnd: HWND; Rgn: THandle; Redraw: BOOL): Integer;
  external 'SetWindowRgn@user32.dll stdcall';
function GetSystemMetrics(Index: Integer): Integer;
  external 'GetSystemMetrics@user32.dll stdcall';

// '#RRGGBB' or '#AARRGGBB' (the app's accent colour) as a TColor (BGR).
function HexToColor(Hex: String; Default: TColor): TColor;
var
  V: Integer;
begin
  Result := Default;
  if (Length(Hex) > 0) and (Hex[1] = '#') then Delete(Hex, 1, 1);
  if Length(Hex) = 8 then Delete(Hex, 1, 2);
  if Length(Hex) <> 6 then Exit;
  V := StrToIntDef('$' + Hex, -1);
  if V < 0 then Exit;
  Result := ((V and $FF) shl 16) or (V and $FF00) or ((V shr 16) and $FF);
end;

// An update the app started (/RELAUNCH given) runs without the wizard; this small
// dark plate above the tray shows it's happening, with its progress, in iPrtSc's
// style and accent (/ACCENT=#RRGGBB).
procedure ShowProgressPlate;
var
  W, H, Pad: Integer;
  Title: TNewStaticText;
begin
  if (not WizardSilent) or (ExpandConstant('{param:relaunch|}') = '') then Exit;
  W := ScaleX(280);
  H := ScaleY(56);
  Pad := ScaleX(14);

  PlateForm := CreateCustomForm(W, H, True, True);   // sizes already scaled
  PlateForm.BorderStyle := bsNone;
  PlateForm.FormStyle := fsStayOnTop;
  PlateForm.Color := $242120;                    // #202124
  PlateForm.ClientWidth := W;
  PlateForm.ClientHeight := H;
  PlateForm.Position := poDesigned;

  Title := TNewStaticText.Create(PlateForm);
  Title.Parent := PlateForm;
  Title.Font.Name := 'Segoe UI';
  Title.Font.Size := 9;
  Title.Font.Color := $F1F1F1;
  Title.Caption := FmtMessage(CustomMessage('UpdatingTo'), ['{#MyAppVersion}']);
  Title.Left := Pad;
  Title.Top := ScaleY(12);

  PlatePercent := TNewStaticText.Create(PlateForm);
  PlatePercent.Parent := PlateForm;
  PlatePercent.Font.Name := 'Segoe UI';
  PlatePercent.Font.Size := 9;
  PlatePercent.Font.Color := $B5B0B0;
  PlatePercent.Caption := '0%';
  PlatePercent.Top := ScaleY(12);
  PlatePercent.Left := W - Pad - PlatePercent.Width;

  PlateTrack := TPanel.Create(PlateForm);
  PlateTrack.Parent := PlateForm;
  PlateTrack.BevelOuter := bvNone;
  PlateTrack.ParentBackground := False;
  PlateTrack.Color := $3F3B3A;                   // #3A3B3F
  PlateTrack.SetBounds(Pad, H - ScaleY(18), W - 2 * Pad, ScaleY(4));

  PlateFill := TPanel.Create(PlateForm);
  PlateFill.Parent := PlateTrack;
  PlateFill.BevelOuter := bvNone;
  PlateFill.ParentBackground := False;
  PlateFill.Color := HexToColor(ExpandConstant('{param:accent|}'), $FF840A);   // #0A84FF
  PlateFill.SetBounds(0, 0, 0, PlateTrack.Height);

  SetWindowRgn(PlateForm.Handle, CreateRoundRectRgn(0, 0, W + 1, H + 1, ScaleX(16), ScaleY(16)), True);
  // Shown the normal way: a window shown behind the form's back (ShowWindow with
  // SW_SHOWNOACTIVATE) never gets its text and bar created, only the background.
  PlateForm.Show;
  // Placed after Show: a setup form centres itself on screen as it's shown.
  // Bottom-right of the primary work area (16/17: SM_CX/CYFULLSCREEN, 4: SM_CYCAPTION).
  PlateForm.Left := GetSystemMetrics(16) - W - ScaleX(12);
  PlateForm.Top := GetSystemMetrics(17) + GetSystemMetrics(4) - H - ScaleY(12);
  PlateForm.Update;
end;

procedure SetPlateProgress(Percent: Integer);
begin
  if PlateForm = nil then Exit;
  if Percent < 0 then Percent := 0;
  if Percent > 100 then Percent := 100;
  PlateFill.Width := PlateTrack.Width * Percent div 100;
  PlatePercent.Caption := IntToStr(Percent) + '%';
  PlatePercent.Left := PlateForm.ClientWidth - ScaleX(14) - PlatePercent.Width;
  PlateForm.Update;
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
begin
  if MaxProgress > 0 then
    SetPlateProgress((Int64(CurProgress) * 100) div MaxProgress);
end;

procedure ClosePlate;
begin
  if PlateForm = nil then Exit;
  SetPlateProgress(100);
  Sleep(400);
  PlateForm.Free;
  PlateForm := nil;
end;

// True when the chosen install folder already contains a previous iPrtSc —
// gates [InstallDelete] so we never wipe an unrelated directory.
function PreviousInstallExists: Boolean;
begin
  Result := FileExists(ExpandConstant('{app}\{#MyAppExeName}'));
end;

function AppIsRunning: Boolean;
begin
  Result := CheckForMutexes(AppMutexName);
end;

// Kill a running iPrtSc so its files aren't locked during install/uninstall.
// The app lives in the tray with no visible window, so a graceful WM_CLOSE
// wouldn't reach it — force-terminate, then wait for the single-instance
// mutex to vanish (process really gone) plus a grace period for file handles.
procedure KillRunningApp;
var
  ResultCode, I: Integer;
begin
  if not AppIsRunning then Exit;
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#MyAppExeName}', '',
       SW_HIDE, ewWaitUntilTerminated, ResultCode);
  for I := 1 to 10 do
  begin
    if not AppIsRunning then Break;
    Sleep(300);
  end;
  Sleep(300);
end;

// Runs after the user commits to installing, right before file operations.
// Moving from the old per-machine install: uninstall the Program Files copy once
// (its uninstaller needs admin rights: one UAC prompt), so there are never two
// iPrtSc copies. Settings in %APPDATA% stay (a silent uninstall never deletes them).
// Only from the wizard: a background update never shows a UAC prompt; if the user
// declined it here, the old copy stays and they're told how to remove it.
procedure RemoveMachineInstall;
var
  Uninstaller: String;
  ResultCode, I: Integer;
begin
  if not RegQueryStringValue(HKLM64, MachineUninstallKey, 'UninstallString', Uninstaller) then Exit;
  if WizardSilent then Exit;
  Uninstaller := RemoveQuotes(Uninstaller);
  if not FileExists(Uninstaller) then Exit;
  Log('Removing the per-machine install: ' + Uninstaller);
  if ShellExec('runas', Uninstaller, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '',
               SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    // The uninstaller hands over to a copy of itself in %TEMP% and returns at once:
    // wait for its entry to go (up to 60 s).
    for I := 1 to 120 do
    begin
      if not RegKeyExists(HKLM64, MachineUninstallKey) then Break;
      Sleep(500);
    end;
  end;
  if RegKeyExists(HKLM64, MachineUninstallKey) then
  begin
    Log('The per-machine install is still there.');
    MsgBox(CustomMessage('OldCopyKept'), mbInformation, MB_OK);
  end;
end;

#ifdef PatchFrom
// A patch carries only the files that changed since {#PatchFrom}, so it installs over
// exactly that version. Anything else: nothing is touched, and an update the app started
// brings the app back (it then downloads the full setup instead).
function InitializeSetup: Boolean;
var
  UserUninstallKey, Installed, Location, Exe: String;
  ResultCode: Integer;
begin
  UserUninstallKey := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{8B4A7C2E-1F3D-4A6B-9C8E-2D5F7A0B1C3E}_is1';
  Installed := '';
  Location := '';
  RegQueryStringValue(HKCU, UserUninstallKey, 'DisplayVersion', Installed);
  RegQueryStringValue(HKCU, UserUninstallKey, 'InstallLocation', Location);
  Exe := AddBackslash(Location) + '{#MyAppExeName}';
  Result := (Installed = '{#PatchFrom}') and (Location <> '') and FileExists(Exe);
  if Result then Exit;
  Log('Patch for {#PatchFrom}, installed: "' + Installed + '" in "' + Location + '"; not installing.');
  if not WizardSilent then
    MsgBox(FmtMessage(CustomMessage('PatchWrongVersion'), ['{#PatchFrom}']), mbError, MB_OK)
  else if (ExpandConstant('{param:relaunch|}') = '1') and FileExists(Exe) and not AppIsRunning then
    Exec(Exe, '', '', SW_SHOWNORMAL, ewNoWait, ResultCode);
end;
#endif

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  ShowProgressPlate;
  AppWasRunning := AppIsRunning;
  KillRunningApp;
  RemoveMachineInstall;
  Result := '';
end;

// After an upgrade, bring the app back if it was running when setup started. The
// app's own updates say it outright, as it exits right after starting setup:
// /RELAUNCH=1 (Restart to update, update at start) or /RELAUNCH=0 (update on Exit).
function ShouldRelaunch: Boolean;
var
  Param: String;
begin
  Param := ExpandConstant('{param:relaunch|}');
  if Param = '' then Result := AppWasRunning
  else Result := Param = '1';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssPostInstall then ClosePlate;
  if (CurStep = ssPostInstall) and ShouldRelaunch then
    Exec(ExpandConstant('{app}\{#MyAppExeName}'), '', '',
         SW_SHOWNORMAL, ewNoWait, ResultCode);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AppDir: String;
  I: Integer;
begin
  // Close the app only AFTER the user confirms the uninstall (an
  // InitializeUninstall kill would fire even if they answer "No").
  if CurUninstallStep = usUninstall then
    KillRunningApp;

  if CurUninstallStep = usPostUninstall then
  begin
    // Drop the per-user autostart value so the next sign-in doesn't try to
    // launch a deleted exe. Written by the app (AutoStart.cs), not setup,
    // so the uninstaller has to remove it explicitly.
    RegDeleteValue(HKEY_CURRENT_USER,
      'Software\Microsoft\Windows\CurrentVersion\Run', '{#MyAppName}');

    // Sweep away {app} if it survived — after taskkill /F the freed file
    // handles can lag (NTFS delayed delete, antivirus scan), so the built-in
    // directory removal races and loses. Retry for a few seconds.
    AppDir := ExpandConstant('{app}');
    for I := 1 to 10 do
    begin
      if not DirExists(AppDir) then Break;
      DelTree(AppDir, True, True, True);
      if not DirExists(AppDir) then Break;
      Sleep(300);
    end;

    // Downloaded updates (UpdateService) are only of use to this install.
    DelTree(ExpandConstant('{localappdata}\iPrtSc\updates'), True, True, True);

    // Ask before removing %APPDATA%\iPrtSc. Defaults to "No" (keep settings);
    // silent uninstalls never prompt and keep the settings.
    if not UninstallSilent then
      if MsgBox(CustomMessage('DeleteSettings'), mbConfirmation,
                MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(ExpandConstant('{userappdata}\iPrtSc'), True, True, True);
  end;
end;
