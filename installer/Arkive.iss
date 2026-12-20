#ifndef AppVersion
  #error AppVersion must be supplied by Build-Installer.ps1
#endif
#ifndef PayloadDirectory
  #error PayloadDirectory must be supplied by Build-Installer.ps1
#endif
#ifndef OutputDirectory
  #error OutputDirectory must be supplied by Build-Installer.ps1
#endif

[Setup]
AppId={{5E7960AB-8D82-46F8-8BDD-4AC968058478}
AppName=Arkive
AppVersion={#AppVersion}
AppPublisher=Arkive contributors
AppPublisherURL=https://github.com/AN-SOTP/Arkive
DefaultDirName={localappdata}\Programs\Arkive
DefaultGroupName=Arkive
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDirectory}
OutputBaseFilename=Arkive-Setup-{#AppVersion}-win-x64
SetupIconFile=..\src\Arkive.App\Assets\Arkive.ico
UninstallDisplayIcon={app}\Arkive.App.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
DisableProgramGroupPage=yes
CloseApplications=yes
RestartApplications=no
ChangesAssociations=yes
AppMutex=Arkive.Application.Update
LicenseFile=..\LICENSE.txt

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked
Name: "fileassociation"; Description: "Add Arkive to Open with for .arkive mod files"

[InstallDelete]
; Up to 0.3.4 the .NET runtime was spread across the install root. The runtime now lives in the runtime folder,
; and a runtime file left next to Arkive.App.exe would make it start as a self-contained app, so every program
; file in the root goes before the new ones are copied. Mods, settings and logs live in the user's data folder.
; Only a folder an earlier Arkive installer filled is cleared (see IsArkiveFolder).
Type: files; Name: "{app}\*.dll"; Check: IsArkiveFolder
Type: files; Name: "{app}\*.json"; Check: IsArkiveFolder
Type: files; Name: "{app}\*.xml"; Check: IsArkiveFolder
Type: files; Name: "{app}\createdump.exe"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\runtimes"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\runtime"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\cs"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\de"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\es"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\fr"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\it"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\ja"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\ko"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\pl"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\pt-BR"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\ru"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\tr"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\zh-Hans"; Check: IsArkiveFolder
Type: filesandordirs; Name: "{app}\zh-Hant"; Check: IsArkiveFolder

[Files]
Source: "{#PayloadDirectory}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Arkive"; Filename: "{app}\Arkive.App.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\Arkive"; Filename: "{app}\Arkive.App.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Classes\Arkive.Mod"; ValueType: string; ValueData: "Arkive mod"; Flags: uninsdeletekey; Tasks: fileassociation
Root: HKCU; Subkey: "Software\Classes\Arkive.Mod\DefaultIcon"; ValueType: string; ValueData: """{app}\Arkive.App.exe"",0"; Tasks: fileassociation
Root: HKCU; Subkey: "Software\Classes\Arkive.Mod\shell\open\command"; ValueType: string; ValueData: """{app}\Arkive.App.exe"" ""%1"""; Tasks: fileassociation
Root: HKCU; Subkey: "Software\Classes\.arkive\OpenWithProgids"; ValueName: "Arkive.Mod"; ValueType: none; Flags: uninsdeletevalue; Tasks: fileassociation

[Run]
Filename: "{app}\Arkive.App.exe"; Description: "Launch Arkive"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: files; Name: "{app}\arkive-previous-version.txt"

[Code]
var
  ArkiveFolderChecked, ArkiveFolder: Boolean;
  PreviousVersion: String;

// True only for a folder an Arkive installer filled: both its program and its installation marker are there.
// Decided once, before the first old file goes (the marker itself is among the files removed).
function IsArkiveFolder(): Boolean;
begin
  if not ArkiveFolderChecked then
  begin
    ArkiveFolder := FileExists(ExpandConstant('{app}\Arkive.App.exe')) and
                    FileExists(ExpandConstant('{app}\arkive-installation.json'));
    if ArkiveFolder then
      GetVersionNumbersString(ExpandConstant('{app}\Arkive.App.exe'), PreviousVersion);
    ArkiveFolderChecked := True;
  end;
  Result := ArkiveFolder;
end;

// Read the old executable before InstallDelete. The pre-0.9.8 updater also
// runs this installer, so both manual installs and automatic restarts work.
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
    IsArkiveFolder();
  if CurStep = ssPostInstall then
  begin
    if PreviousVersion = '' then PreviousVersion := '{#AppVersion}';
    if not SaveStringToFile(ExpandConstant('{app}\arkive-previous-version.txt'), AnsiString(PreviousVersion), False) then
      Log('Could not save the previous Arkive version for release notes.');
  end;
end;

function InitializeSetup(): Boolean;
begin
  Result := not CheckForMutexes('Arkive.Application.Update');
  if not Result then
    MsgBox('Close Arkive after its current operation finishes, then run this installer again. Your mod data will be kept.', mbInformation, MB_OK);
end;
