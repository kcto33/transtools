#define MyAppName "transtools"
#define MyAppPublisher "transtools"
#define MyAppExeName "transtools.exe"

#ifndef MyAppVersion
#define MyAppVersion "0.0.0"
#endif

#ifndef SourceDir
#define SourceDir "..\artifacts\packages\transtools-win-x64-onefile-latest"
#endif

#ifndef OutputDir
#define OutputDir "..\artifacts\installers"
#endif

[Setup]
AppId={{35E7E01E-E816-4A0D-8A36-7D6E7078F85A}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
OutputBaseFilename=transtools-{#MyAppVersion}-setup
SetupIconFile=..\ScreenTranslator\Assets\tray.ico
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
UsePreviousAppDir=yes
UsePreviousPrivileges=yes
UsePreviousTasks=yes
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent; Check: IsManualInstall
Filename: "{app}\{#MyAppExeName}"; Parameters: "{code:GetUpdateArguments}"; Flags: nowait runasoriginaluser; Check: IsInAppUpdate

[Code]
const
  UpdateSynchronize = $00100000;
  UpdateEventModifyState = $0002;
  UpdateWaitSucceeded = 0;

var
  UpdateParentExited: Boolean;

function OpenUpdateProcess(Access: LongWord; InheritHandle: Integer; ProcessId: LongWord): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function OpenUpdateReadyEvent(Access: LongWord; InheritHandle: Integer; Name: String): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SignalUpdateReadyEvent(Handle: THandle): Integer;
  external 'SetEvent@kernel32.dll stdcall';
function WaitForUpdateProcess(Handle: THandle; Milliseconds: LongWord): LongWord;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseUpdateHandle(Handle: THandle): Integer;
  external 'CloseHandle@kernel32.dll stdcall';

function IsInAppUpdate: Boolean;
begin
  Result := ExpandConstant('{param:UPDATE|0}') = '1';
end;

function IsManualInstall: Boolean;
begin
  Result := not IsInAppUpdate;
end;

function GetUpdateArguments(Param: String): String;
var
  SettingsPath: String;
begin
  SettingsPath := ExpandConstant('{param:UPDATESETTINGS|}');
  Result := '';
  if SettingsPath <> '' then
    Result := '--settings-file "' + SettingsPath + '"';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ParentId: Integer;
  ReadyName: String;
  ParentHandle: THandle;
  ReadyHandle: THandle;
begin
  Result := '';
  if not IsInAppUpdate or UpdateParentExited then
    Exit;

  ParentId := StrToIntDef(ExpandConstant('{param:UPDATEPID|0}'), 0);
  ReadyName := ExpandConstant('{param:UPDATEREADY|}');
  if (ParentId <= 0) or (Pos('Local\transtools-update-ready-', ReadyName) <> 1) then
  begin
    Result := 'Invalid update session. Please start the update again from transtools.';
    Exit;
  end;

  ParentHandle := OpenUpdateProcess(UpdateSynchronize, 0, ParentId);
  if ParentHandle = 0 then
  begin
    Result := 'The original application is unavailable. Please start the update again.';
    Exit;
  end;
  try
    ReadyHandle := OpenUpdateReadyEvent(UpdateEventModifyState, 0, ReadyName);
    if ReadyHandle = 0 then
    begin
      Result := 'The update session has expired. Please start the update again.';
      Exit;
    end;
    try
      if SignalUpdateReadyEvent(ReadyHandle) = 0 then
      begin
        Result := 'Unable to notify transtools that the installer is ready.';
        Exit;
      end;
    finally
      CloseUpdateHandle(ReadyHandle);
    end;

    Log('Installer ready; waiting for transtools to save its configuration and exit.');
    if WaitForUpdateProcess(ParentHandle, 120000) <> UpdateWaitSucceeded then
      Result := 'transtools did not exit in time. Please close it and start the update again.'
    else
      UpdateParentExited := True;
  finally
    CloseUpdateHandle(ParentHandle);
  end;
end;
