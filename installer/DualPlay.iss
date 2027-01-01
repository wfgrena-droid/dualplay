#define MyVersion "0.7.1"
#ifndef BuildDirectory
#define BuildDirectory "..\out\win-x64"
#endif
[Setup]
AppId={{AA8D9265-A4CC-4DD6-B303-D8F5A431CF53}
AppName=DualPlay
AppVersion={#MyVersion}
AppPublisher=DualPlay
DefaultDirName={localappdata}\Programs\DualPlay
DefaultGroupName=DualPlay
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputDir=..\out\packages
OutputBaseFilename=DualPlay-Setup-{#MyVersion}-x64
SetupIconFile=..\assets\DualPlay.ico
UninstallDisplayIcon={app}\DualPlay.exe
WizardStyle=modern
LicenseFile=..\licenses\Windows-SDK.rtf
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "{#BuildDirectory}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\DualPlay"; Filename: "{app}\DualPlay.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\DualPlay"; Filename: "{app}\DualPlay.exe"; WorkingDir: "{app}"; Tasks: desktopicon; Check: NeedsDesktopShortcut

[Code]
const
  PackageFamily = 'DualPlay.Desktop_gydwywxvm053j';
  PackageArguments = 'shell:AppsFolder\DualPlay.Desktop_gydwywxvm053j!DualPlay';
  InsufficientBuffer = 122;

function GetPackagesByPackageFamily(Family: String; var Count: LongWord;
  Names: LongWord; var BufferLength: LongWord; Buffer: LongWord): Integer;
  external 'GetPackagesByPackageFamily@kernel32.dll stdcall';

function PackagedDualPlayInstalled: Boolean;
var
  Count, BufferLength: LongWord;
begin
  Count := 0;
  BufferLength := 0;
  Result := (GetPackagesByPackageFamily(PackageFamily, Count, 0, BufferLength, 0) = InsufficientBuffer)
    and (Count > 0);
end;

procedure RefreshDesktopShortcut;
var
  LinkPath, AppPath, ExplorerPath, Destination, Arguments, OldTarget, OldArguments: String;
  Shell, Shortcut: Variant;
  IsPackageLink: Boolean;
begin
  LinkPath := ExpandConstant('{autodesktop}\DualPlay.lnk');
  if not FileExists(LinkPath) then
    Exit;
  AppPath := ExpandConstant('{app}\DualPlay.exe');
  ExplorerPath := ExpandConstant('{win}\explorer.exe');
  try
    Shell := CreateOleObject('WScript.Shell');
    Shortcut := Shell.CreateShortcut(LinkPath);
    OldTarget := Shortcut.TargetPath;
    OldArguments := Shortcut.Arguments;
    IsPackageLink := (CompareText(OldTarget, ExplorerPath) = 0)
      and (CompareText(OldArguments, PackageArguments) = 0);
    if not IsPackageLink and (CompareText(OldTarget, AppPath) <> 0) and
      (CompareText(OldTarget, ExpandConstant('{localappdata}\Programs\DualPlay\DualPlay.exe')) <> 0) then
      Exit;

    Destination := AppPath;
    Arguments := '';
    if PackagedDualPlayInstalled then begin
      Destination := ExplorerPath;
      Arguments := PackageArguments;
    end;
    if (CompareText(OldTarget, Destination) = 0) and (CompareText(OldArguments, Arguments) = 0) then
      Exit;

    Shortcut.TargetPath := Destination;
    Shortcut.Arguments := Arguments;
    Shortcut.WorkingDirectory := ExpandConstant('{app}');
    Shortcut.IconLocation := AppPath + ',0';
    Shortcut.Save;
  except
    Log('Could not update the existing DualPlay desktop shortcut: ' + GetExceptionMessage);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    RefreshDesktopShortcut;
end;

function NeedsDesktopShortcut: Boolean;
begin
  Result := not FileExists(ExpandConstant('{autodesktop}\DualPlay.lnk'));
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var Value: String;
begin
  if (Step = usUninstall) and
     RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'DualPlay', Value) and
     (CompareText(Value, '"' + ExpandConstant('{app}\DualPlay.exe') + '"') = 0) then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'DualPlay');
end;
