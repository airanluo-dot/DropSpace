#ifndef AppVersion
  #error AppVersion must be supplied by scripts/Build-Installer.ps1
#endif
#ifndef VersionInfoVersion
  #error VersionInfoVersion must be supplied by scripts/Build-Installer.ps1
#endif
#ifndef VersionCode
  #error VersionCode must be supplied by scripts/Build-Installer.ps1
#endif
#ifndef SourceExe
  #error SourceExe must be supplied by scripts/Build-Installer.ps1
#endif
#ifndef OutputDir
  #error OutputDir must be supplied by scripts/Build-Installer.ps1
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "DropSpaceSetup"
#endif

[Setup]
AppId={{E11EC281-BCE7-4F98-8EEF-2387E202CF0F}
AppName=DropSpace
AppVersion={#AppVersion}
AppVerName=DropSpace {#AppVersion}
AppPublisher=DropSpace
AppPublisherURL=https://github.com/airanluo-dot/DropSpace
AppSupportURL=https://github.com/airanluo-dot/DropSpace/issues
AppUpdatesURL=https://github.com/airanluo-dot/DropSpace/releases
DefaultDirName={localappdata}\Programs\DropSpace
DefaultGroupName=DropSpace
DisableProgramGroupPage=auto
AllowNoIcons=yes
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
SetupIconFile=..\src\DropSpace.App\Assets\AppIcon.ico
UninstallDisplayIcon={app}\DropSpace.exe
UninstallDisplayName=DropSpace
Uninstallable=yes
CreateUninstallRegKey=yes
UninstallFilesDir={app}\uninstall
UsePreviousAppDir=yes
UsePreviousGroup=yes
UsePreviousTasks=yes
UninstallLogMode=append
PrivilegesRequired=lowest
SetupArchitecture=x64
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.20348
CloseApplications=no
RestartApplications=no
ChangesAssociations=no
ChangesEnvironment=no
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern dynamic
VersionInfoVersion={#VersionInfoVersion}
VersionInfoTextVersion={#AppVersion}
VersionInfoCompany=DropSpace
VersionInfoDescription=DropSpace Setup
VersionInfoProductName=DropSpace
VersionInfoProductVersion={#VersionInfoVersion}
VersionInfoProductTextVersion={#AppVersion}
SignedUninstaller=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl,localization\en-US.isl"
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl,localization\zh-CN.isl"
Name: "chinesetraditional"; MessagesFile: "compiler:Languages\ChineseTraditional.isl,localization\zh-TW.isl"
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl,localization\ja-JP.isl"
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl,localization\ko-KR.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl,localization\de-DE.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl,localization\fr-FR.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl,localization\es-ES.isl"
Name: "brazilianportuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl,localization\pt-BR.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl,localization\ru-RU.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "explorercontext"; Description: "{cm:ExplorerContextTask}"; GroupDescription: "{cm:IntegrationGroup}"
Name: "sendtointegration"; Description: "{cm:SendToTask}"; GroupDescription: "{cm:IntegrationGroup}"
Name: "cleaninstall"; Description: "{cm:CleanInstallTask}"; GroupDescription: "{cm:CleanInstallGroup}"; Flags: unchecked checkedonce; Check: CanChooseCleanInstall

[Files]
Source: "{#SourceExe}"; DestDir: "{app}"; DestName: "DropSpace.exe"; Flags: ignoreversion
#ifdef IdentityPackage
Source: "{#IdentityPackage}"; DestDir: "{app}"; DestName: "DropSpace.Identity.msix"; Flags: ignoreversion
Source: "DropSpace.Identity.ps1"; DestDir: "{app}"; DestName: "DropSpace.Identity.ps1"; Flags: ignoreversion
#endif

[Icons]
Name: "{autoprograms}\DropSpace"; Filename: "{app}\DropSpace.exe"; WorkingDir: "{app}"; IconFilename: "{app}\DropSpace.exe"; IconIndex: 0
Name: "{autodesktop}\DropSpace"; Filename: "{app}\DropSpace.exe"; WorkingDir: "{app}"; IconFilename: "{app}\DropSpace.exe"; IconIndex: 0; Tasks: desktopicon
Name: "{usersendto}\DropSpace"; Filename: "{app}\DropSpace.exe"; Parameters: "--shell-add --source sendto --"; WorkingDir: "{app}"; IconFilename: "{app}\DropSpace.exe"; IconIndex: 0; Tasks: sendtointegration

[Registry]
Root: HKCU64; Subkey: "Software\DropSpace\Install"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletekey
Root: HKCU64; Subkey: "Software\DropSpace\Install"; ValueType: string; ValueName: "DisplayVersion"; ValueData: "{#AppVersion}"; Flags: uninsdeletekey
Root: HKCU64; Subkey: "Software\DropSpace\Install"; ValueType: dword; ValueName: "VersionCode"; ValueData: "{#VersionCode}"; Flags: uninsdeletekey
Root: HKCU64; Subkey: "Software\Classes\AllFileSystemObjects\shell\DropSpace.SendToSpace"; ValueType: string; ValueName: "MUIVerb"; ValueData: "{cm:SendToDropSpace}"; Flags: uninsdeletekey; Tasks: explorercontext
Root: HKCU64; Subkey: "Software\Classes\AllFileSystemObjects\shell\DropSpace.SendToSpace"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\DropSpace.exe,0"; Flags: uninsdeletekey; Tasks: explorercontext
Root: HKCU64; Subkey: "Software\Classes\AllFileSystemObjects\shell\DropSpace.SendToSpace"; ValueType: string; ValueName: "MultiSelectModel"; ValueData: "Player"; Flags: uninsdeletekey; Tasks: explorercontext
Root: HKCU64; Subkey: "Software\Classes\AllFileSystemObjects\shell\DropSpace.SendToSpace"; ValueType: none; ValueName: "NeverDefault"; Flags: uninsdeletekey; Tasks: explorercontext
Root: HKCU64; Subkey: "Software\Classes\AllFileSystemObjects\shell\DropSpace.SendToSpace\command"; ValueType: string; ValueName: ""; ValueData: """{app}\DropSpace.exe"" --shell-add --source explorer-context-menu ""%1"""; Flags: uninsdeletekey; Tasks: explorercontext

[Run]
#ifdef IdentityPackage
Filename: "{sysnative}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{app}\DropSpace.Identity.ps1"" -Action Register -PackagePath ""{app}\DropSpace.Identity.msix"" -ExternalLocation ""{app}"""; StatusMsg: "{cm:RegisterIdentity}"; Flags: runhidden waituntilterminated
#endif
Filename: "{app}\DropSpace.exe"; Description: "{cm:LaunchProgram,DropSpace}"; Flags: nowait postinstall skipifsilent; Check: ShouldOfferLaunch
Filename: "{app}\DropSpace.exe"; Parameters: "--startup --updated {#AppVersion}"; WorkingDir: "{app}"; Flags: nowait; Check: IsUpdateMode

#ifdef IdentityPackage
[UninstallRun]
Filename: "{sysnative}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{app}\DropSpace.Identity.ps1"" -Action Unregister"; RunOnceId: "RemoveDropSpaceIdentity"; Flags: runhidden waituntilterminated
#endif

[UninstallDelete]
Type: files; Name: "{app}\install.version"
; UninstallFilesDir is a dedicated child directory. Remove it and the selected
; install root only when they are empty; never recurse through a custom path.
Type: dirifempty; Name: "{app}\uninstall"
Type: dirifempty; Name: "{app}"

[Code]
const
  { FILE_FLAG_OPEN_REPARSE_POINT + FILE_FLAG_BACKUP_SEMANTICS }
  ProbePathFlags = $02200000;
  DeleteAccess = $00010000;
  DirectoryAndReparse = $410;
  TranslationPrefix = 'DropSpace/Translation/';
  StartupKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  EventModifyState = $0002;
  SynchronizeAccess = $00100000;
  QueryLimitedInformation = $1000;
  WaitObject0 = 0;
  MaintenanceWaitMilliseconds = 30000;
  SnapshotProcesses = $00000002;
  ErrorNoMoreFiles = 18;
  ErrorInvalidParameter = 87;

var
  DeleteDataCheckBox: TNewCheckBox;
  DeleteDataDescription: TNewStaticText;
  PurgeDataRequested: Boolean;
  CleanInstallApproved, CleanInstallFailed: Boolean;

function OpenEvent(DesiredAccess: DWORD; InheritHandle: BOOL; Name: String): HANDLE;
external 'OpenEventW@kernel32.dll stdcall';

function SignalEvent(EventHandle: HANDLE): BOOL;
external 'SetEvent@kernel32.dll stdcall';

function WaitForSingleObject(EventHandle: HANDLE; Milliseconds: DWORD): DWORD;
external 'WaitForSingleObject@kernel32.dll stdcall';

function CloseKernelHandle(Handle: HANDLE): BOOL;
external 'CloseHandle@kernel32.dll stdcall';

function OpenProcess(Access: DWORD; InheritHandle: BOOL; ProcessId: DWORD): HANDLE;
external 'OpenProcess@kernel32.dll stdcall';

function QueryProcessPath(Process: HANDLE; Flags: DWORD; Buffer: String; var Characters: DWORD): BOOL;
external 'QueryFullProcessImageNameW@kernel32.dll stdcall';

type
  TProcessHandles = array of HANDLE;
  { PROCESSENTRY32W, SDK x64 layout. Pascal Script records are packed. }
  TProcessEntry = record
    Size, Usage, ProcessId, HeapAlignment: DWORD;
    DefaultHeap: NativeUInt;
    ModuleId, Threads, ParentId, Priority, Flags: DWORD;
    ExeName: array[0..259] of Char;
    TrailingAlignment: DWORD;
  end;

function CreateProcessSnapshot(Flags, ProcessId: DWORD): HANDLE;
external 'CreateToolhelp32Snapshot@kernel32.dll stdcall';

function ProcessFirst(Snapshot: HANDLE; var Entry: TProcessEntry): BOOL;
external 'Process32FirstW@kernel32.dll stdcall';

function ProcessNext(Snapshot: HANDLE; var Entry: TProcessEntry): BOOL;
external 'Process32NextW@kernel32.dll stdcall';

function FindInstalledProcesses(const InstalledPath: String; var Processes: TProcessHandles): Boolean;
var
  Snapshot, Process: HANDLE;
  Entry: TProcessEntry;
  ImagePath, Name: String;
  I, Count: Integer;
  Characters, ErrorCode: DWORD;
begin
  Result := True;
  if not FileExists(InstalledPath) then Exit;
  Result := False;
  Snapshot := CreateProcessSnapshot(SnapshotProcesses, 0);
  if Snapshot = HANDLE(-1) then
  begin
    Log(Format('Could not enumerate processes (Win32 error %d).', [DLLGetLastError]));
    Exit;
  end;
  try
    Entry.Size := SizeOf(Entry);
    if not ProcessFirst(Snapshot, Entry) then Exit;
    repeat
      Name := '';
      for I := 0 to 259 do
      begin
        if Entry.ExeName[I] = #0 then Break;
        Name := Name + Entry.ExeName[I];
      end;
      if CompareText(Name, ExtractFileName(InstalledPath)) = 0 then
      begin
        Process := OpenProcess(QueryLimitedInformation or SynchronizeAccess, False, Entry.ProcessId);
        if Process = 0 then
        begin
          ErrorCode := DLLGetLastError;
          { A process can leave the snapshot before OpenProcess runs. }
          if ErrorCode <> ErrorInvalidParameter then
          begin
            Log(Format('Could not inspect DropSpace PID %d (Win32 error %d).', [Entry.ProcessId, ErrorCode]));
            Exit;
          end;
        end
        else
        try
          Characters := 32768;
          SetLength(ImagePath, Characters);
          if not QueryProcessPath(Process, 0, ImagePath, Characters) then
          begin
            ErrorCode := DLLGetLastError;
            if WaitForSingleObject(Process, 0) <> WaitObject0 then
            begin
              Log(Format('Could not identify DropSpace PID %d (Win32 error %d).', [Entry.ProcessId, ErrorCode]));
              Exit;
            end;
          end
          else if CompareText(Copy(ImagePath, 1, Characters), InstalledPath) = 0 then
          begin
            Count := GetArrayLength(Processes);
            SetArrayLength(Processes, Count + 1);
            Processes[Count] := Process;
            Process := 0;
          end;
        finally
          if Process <> 0 then CloseKernelHandle(Process);
        end;
      end;
    until not ProcessNext(Snapshot, Entry);
    ErrorCode := DLLGetLastError;
    Result := ErrorCode = ErrorNoMoreFiles;
  finally
    CloseKernelHandle(Snapshot);
  end;
end;

function HasParameter(const Name: String): Boolean;
var
  Index: Integer;
begin
  Result := False;
  for Index := 1 to ParamCount do
  begin
    if CompareText(ParamStr(Index), Name) = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function IsUpdateMode(): Boolean;
begin
  Result := HasParameter('/UPDATE');
end;

{ The interactive task is never restored and is unavailable to silent installs
  and the updater. Re-entering the Ready page requires a fresh decision. }
function CanChooseCleanInstall: Boolean;
begin
  Result := not WizardSilent and not IsUpdateMode;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID <> wpReady then Exit;
  CleanInstallApproved := False;
  if CanChooseCleanInstall and WizardIsTaskSelected('cleaninstall') then
  begin
    CleanInstallApproved := MsgBox(CustomMessage('CleanInstallTitle') + #13#10#13#10 +
      CustomMessage('CleanInstallWarning'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
    Result := CleanInstallApproved;
  end;
end;

function ShouldOfferLaunch: Boolean;
begin
  Result := not IsUpdateMode and not CleanInstallFailed;
end;

function GetCustomSetupExitCode: Integer;
begin
  if CleanInstallFailed then Result := 9 else Result := 0;
end;

function OpenDataPath(Name: String; Access, Share: DWORD; Security: NativeUInt;
  Disposition, Flags: DWORD; Template: HANDLE): HANDLE;
external 'CreateFileW@kernel32.dll stdcall';

function FinalPath(FileHandle: HANDLE; Path: String; Count, Flags: DWORD): DWORD;
external 'GetFinalPathNameByHandleW@kernel32.dll stdcall';

function PathAttributes(Name: String): DWORD;
external 'GetFileAttributesW@kernel32.dll stdcall';

function ResolveDirectory(const Path: String; var Resolved: String): Boolean;
var
  Dir: HANDLE;
  Count: DWORD;
begin
  Result := False;
  Dir := OpenDataPath(Path, 0, 7, 0, 3, $02000000, 0);
  if Dir = HANDLE(-1) then Exit;
  try
    SetLength(Resolved, 32768);
    Count := FinalPath(Dir, Resolved, 32768, 0);
    if (Count = 0) or (Count >= 32768) then Exit;
    SetLength(Resolved, Count);
    Result := True;
  finally
    CloseKernelHandle(Dir);
  end;
end;

{ Resolve the closest existing ancestor as well as missing destination names.
  The installation directory may not exist yet, while a parent is a junction. }
function ResolvePlannedDirectory(const Path: String; var Resolved: String): Boolean;
var
  Candidate, Parent, Suffix, Leaf: String;
  Attributes, ErrorCode: DWORD;
begin
  Result := False;
  Candidate := RemoveBackslashUnlessRoot(ExpandFileName(Path));
  Suffix := '';
  while True do
  begin
    Attributes := PathAttributes(Candidate);
    if Attributes <> $FFFFFFFF then
    begin
      if (Attributes and $10) = 0 then Exit;
      if not ResolveDirectory(Candidate, Resolved) then Exit;
      if Suffix <> '' then Resolved := AddBackslash(Resolved) + Suffix;
      Result := True;
      Exit;
    end;
    ErrorCode := DLLGetLastError;
    if (ErrorCode <> 2) and (ErrorCode <> 3) then Exit;
    Parent := ExtractFileDir(Candidate);
    Leaf := ExtractFileName(Candidate);
    if (Parent = '') or (Leaf = '') or
       (CompareText(Parent, Candidate) = 0) then Exit;
    if Suffix = '' then Suffix := Leaf
    else Suffix := AddBackslash(Leaf) + Suffix;
    Candidate := RemoveBackslashUnlessRoot(Parent);
  end;
end;

function WithinData(const Path, Data: String): Boolean;
begin
  Result := CompareText(Copy(AddBackslash(Path), 1, Length(AddBackslash(Data))),
    AddBackslash(Data)) = 0;
end;

type
  { WIN32_FIND_DATAW: Pascal Script records are packed; size is 592 bytes. }
  TDataFindRecord = record
    Attributes: DWORD;
    CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh: DWORD;
    SizeHigh, SizeLow, Reserved0, Reserved1: DWORD;
    FileName: array[0..259] of Char;
    AlternateName: array[0..13] of Char;
  end;

{ Built-in FindFirst/FindNext do not update DLLGetLastError. Import the Win32
  functions so each failure has its own captured error, not a stale probe error. }
function FindDataFirst(Name: String; var Item: TDataFindRecord): HANDLE;
external 'FindFirstFileW@kernel32.dll stdcall';

function FindDataNext(Search: HANDLE; var Item: TDataFindRecord): BOOL;
external 'FindNextFileW@kernel32.dll stdcall';

function CloseDataSearch(Search: HANDLE): BOOL;
external 'FindClose@kernel32.dll stdcall';

{ Detect in-use files before changing anything. Do not descend through
  junctions or symbolic links. DELETE access here only probes sharing. }
function CanRemoveDataTree(const Directory: String): Boolean;
var
  Item: TDataFindRecord;
  Name: String;
  Search, Probe: HANDLE;
  I: Integer;
begin
  Result := False;
  Probe := OpenDataPath(Directory, DeleteAccess, 7, 0, 3, ProbePathFlags, 0);
  if Probe = HANDLE(-1) then Exit;
  CloseKernelHandle(Probe);
  Search := FindDataFirst(AddBackslash(Directory) + '*', Item);
  if Search = HANDLE(-1) then
  begin
    Result := DLLGetLastError = 2;
    Exit;
  end;
  try
    repeat
      Name := '';
      for I := 0 to 259 do
      begin
        if Item.FileName[I] = #0 then Break;
        Name := Name + Item.FileName[I];
      end;
      if (Name <> '.') and (Name <> '..') then
      begin
        Name := AddBackslash(Directory) + Name;
        if (Item.Attributes and DirectoryAndReparse) = $10 then
        begin
          if not CanRemoveDataTree(Name) then Exit;
        end
        else
        begin
          Probe := OpenDataPath(Name, DeleteAccess, 7, 0, 3, ProbePathFlags, 0);
          if Probe = HANDLE(-1) then Exit;
          CloseKernelHandle(Probe);
        end;
      end;
    until not FindDataNext(Search, Item);
    Result := DLLGetLastError = ErrorNoMoreFiles;
  finally
    CloseDataSearch(Search);
  end;
end;

function SafeDataRoot(const Data: String): Boolean;
var
  App, ActualApp, ActualData: String;
  Attributes, ErrorCode: DWORD;
begin
  Result := False;
  if CheckForMutexes('Local\DropSpace.Running.v1') then Exit;
  App := ExpandFileName(ExpandConstant('{app}'));
  if WithinData(App, Data) then Exit;
  Attributes := PathAttributes(Data);
  if Attributes = $FFFFFFFF then
  begin
    ErrorCode := DLLGetLastError;
    if (ErrorCode <> 2) and (ErrorCode <> 3) then Exit;
    if not ResolvePlannedDirectory(Data, ActualData) then Exit;
  end
  else
  begin
    if (Attributes and DirectoryAndReparse) <> $10 then Exit;
    if not ResolveDirectory(Data, ActualData) then Exit;
  end;
  if not ResolvePlannedDirectory(App, ActualApp) then Exit;
  if WithinData(ActualApp, ActualData) then Exit;
  if Attributes = $FFFFFFFF then Result := True
  else Result := CanRemoveDataTree(Data);
end;

function EnumerateTranslationTargets(Filter: String; Flags: DWORD;
  var Count: DWORD; var Entries: NativeUInt): BOOL;
external 'CredEnumerateW@advapi32.dll stdcall';

procedure FreeTranslationTargets(Entries: NativeUInt);
external 'CredFree@advapi32.dll stdcall';

function RemoveTranslationTarget(Name: String; Kind, Flags: DWORD): BOOL;
external 'CredDeleteW@advapi32.dll stdcall';

procedure ReadPointer(var Target: NativeUInt; Source, Size: NativeUInt);
external 'RtlMoveMemory@kernel32.dll stdcall';

function CopyTargetName(Buffer: String; Source: NativeUInt; Size: Integer): NativeUInt;
external 'lstrcpynW@kernel32.dll stdcall';

function OwnedTarget(const Name: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  if (Length(Name) <> Length(TranslationPrefix) + 32) or
     (Copy(Name, 1, Length(TranslationPrefix)) <> TranslationPrefix) then Exit;
  for I := Length(TranslationPrefix) + 1 to Length(Name) do
    if Pos(Name[I], '0123456789abcdefABCDEF') = 0 then Exit;
  Result := True;
end;

{ Include orphaned profile IDs. Inspect only TargetName, never the credential
  blob. Generic targets use TranslationCredentials.Target's exact GUID form. }
function ClearTranslationKeys: Boolean;
var
  Entries, Entry, NamePtr: NativeUInt;
  Count, I: DWORD;
  Name: String;
begin
  Result := False;
  if not EnumerateTranslationTargets(TranslationPrefix + '*', 0, Count, Entries) then
  begin
    Result := DLLGetLastError = 1168;
    Exit;
  end;
  try
    I := 0;
    while I < Count do
    begin
      ReadPointer(Entry, Entries + I * SizeOf(Entry), SizeOf(Entry));
      { CREDENTIALW starts with two DWORD fields followed by TargetName. }
      ReadPointer(NamePtr, Entry + 8, SizeOf(NamePtr));
      SetLength(Name, Length(TranslationPrefix) + 34);
      if CopyTargetName(Name, NamePtr, Length(Name)) = 0 then Exit;
      SetLength(Name, Pos(#0, Name) - 1);
      if OwnedTarget(Name) then
        if not RemoveTranslationTarget(Name, 1, 0) then
          if DLLGetLastError <> 1168 then Exit;
      I := I + 1;
    end;
    Result := True;
  finally
    FreeTranslationTargets(Entries);
  end;
end;

function DeleteStartupKeyValue(Key: HKEY; SubKey, Name: String): LongInt;
external 'RegDeleteKeyValueW@advapi32.dll stdcall';

function ClearStartupEntry: Boolean;
var
  ErrorCode: LongInt;
begin
  { Sign-extended HKEY_CURRENT_USER, not Inno's registry-view root-key flags. }
  ErrorCode := DeleteStartupKeyValue(HKEY(-2147483647), StartupKey, 'DropSpace');
  { Missing values and keys are idempotent; access failures are not absence. }
  Result := (ErrorCode = 0) or (ErrorCode = 2) or (ErrorCode = 3);
end;

function ClearLocalData: Boolean;
var
  Data: String;
  Attributes, ErrorCode: DWORD;
begin
  Result := False;
  Data := ExpandConstant('{localappdata}\DropSpace');
  if not SafeDataRoot(Data) then Exit;
  { Check the root again at deletion time. DirExists also returns False on
    access errors. Only a verified absence permits orphan credential cleanup. }
  Attributes := PathAttributes(Data);
  if Attributes <> $FFFFFFFF then
  begin
    if (Attributes and DirectoryAndReparse) <> $10 then Exit;
    { The pinned Inno 7 DelTree does not follow directory reparse points.
      Only the fixed app root is a deletion target, never paths in settings. }
    if not DelTree(Data, True, True, True) then Exit;
    if PathAttributes(Data) <> $FFFFFFFF then Exit;
  end;
  ErrorCode := DLLGetLastError;
  if (ErrorCode <> 2) and (ErrorCode <> 3) then Exit;
  { A failed tree removal can leave active profiles. Keep their credentials
    and startup state until the tree is gone. Orphaned targets are retryable. }
  if not ClearTranslationKeys then Exit;
  Result := ClearStartupEntry;
end;

function InitializeSetup: Boolean;
var
  InstalledVersionCode: Cardinal;
begin
  Result := True;
  if RegQueryDWordValue(HKCU64, 'Software\DropSpace\Install', 'VersionCode', InstalledVersionCode) and
     (InstalledVersionCode > {#VersionCode}) and
     (not HasParameter('/ALLOWDOWNGRADE=1')) then
  begin
    MsgBox(
      CustomMessage('DowngradeBlocked'),
      mbError,
      MB_OK);
    Result := False;
  end;
end;

function RequestMaintenanceShutdown(): Boolean;
var
  Processes: TProcessHandles;
  RequestEvent: HANDLE;
  I: Integer;
begin
  Result := False;
  try
    if not FindInstalledProcesses(ExpandConstant('{app}\DropSpace.exe'), Processes) then Exit;
    if (GetArrayLength(Processes) > 0) and CheckForMutexes('Local\DropSpace.Running.v1') then
    begin
      RequestEvent := OpenEvent(EventModifyState, False, 'Local\DropSpace.MaintenanceShutdown.v1');
      if RequestEvent <> 0 then
      try
        if not SignalEvent(RequestEvent) then Exit;
      finally
        CloseKernelHandle(RequestEvent);
      end;
    end;

    { Old versions can release the running mutex and signal Stopped before native teardown.
      The handle stays tied to this exact process even if Windows later reuses its PID. }
    for I := 0 to GetArrayLength(Processes) - 1 do
      if WaitForSingleObject(Processes[I], MaintenanceWaitMilliseconds) <> WaitObject0 then
      begin
        Log('The installed DropSpace process has not exited.');
        Exit;
      end;
    Result := True;
  finally
    for I := 0 to GetArrayLength(Processes) - 1 do
      CloseKernelHandle(Processes[I]);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not RequestMaintenanceShutdown() then
  begin
    Result := CustomMessage('InstallCloseBlocked');
    Exit;
  end;
  if CleanInstallApproved then
  begin
    if CheckForMutexes('Local\DropSpace.Running.v1') then
      Result := CustomMessage('InstallCloseBlocked')
    else if not SafeDataRoot(ExpandConstant('{localappdata}\DropSpace')) then
      Result := CustomMessage('CleanInstallBlocked');
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
  begin
    { Task selections are authoritative before installation starts.  Remove
      only stale DropSpace integration points when a user turns a task off;
      selected [Registry]/[Icons] entries are then created by Setup. }
    Log('DropSpace task selection before install: ' + WizardSelectedTasks(False));
    if not WizardIsTaskSelected('explorercontext') then
      RegDeleteKeyIncludingSubkeys(HKCU64, 'Software\Classes\AllFileSystemObjects\shell\DropSpace.SendToSpace');
    if not WizardIsTaskSelected('sendtointegration') then
      DeleteFile(ExpandConstant('{usersendto}\DropSpace.lnk'));
  end
  else if CurStep = ssPostInstall then
  begin
    SaveStringToFile(ExpandConstant('{app}\install.version'), '{#AppVersion}', False);
    { Only a successful interactive installation can commit the reset. }
    if CleanInstallApproved and CanChooseCleanInstall and WizardIsTaskSelected('cleaninstall') then
    begin
      CleanInstallFailed := True;
      if ClearLocalData() then
        CleanInstallFailed := False
      else
        MsgBox(CustomMessage('CleanInstallFailed'), mbError, MB_OK);
    end;
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  { After the error dialog is dismissed, the ordinary success text would
    suggest launching a partially reset profile. Keep the retry hint visible. }
  if (CurPageID = wpFinished) and CleanInstallFailed then
  begin
    WizardForm.FinishedLabel.Caption := CustomMessage('CleanInstallFailed');
    WizardForm.FinishedLabel.AdjustHeight;
  end;
end;

function InitializeUninstall: Boolean;
begin
  { Snapshot the command-line choice before the progress UI is created.  Inno
    evaluates uninstall section checks late in the transaction, when wizard
    controls are not a reliable source of silent-mode state. }
  PurgeDataRequested := HasParameter('/PURGEDATA=1');
  Result := RequestMaintenanceShutdown();
  if not Result and not UninstallSilent then
    MsgBox(
      CustomMessage('UninstallCloseBlocked'),
      mbError,
      MB_OK);
end;

procedure InitializeUninstallProgressForm;
begin
  DeleteDataCheckBox := TNewCheckBox.Create(UninstallProgressForm);
  DeleteDataCheckBox.Parent := UninstallProgressForm;
  DeleteDataCheckBox.Left := UninstallProgressForm.StatusLabel.Left;
  DeleteDataCheckBox.Top := UninstallProgressForm.StatusLabel.Top + UninstallProgressForm.StatusLabel.Height + ScaleY(16);
  DeleteDataCheckBox.Width := UninstallProgressForm.StatusLabel.Width;
  DeleteDataCheckBox.Height := ScaleY(24);
  DeleteDataCheckBox.Caption := CustomMessage('DeleteData');
  DeleteDataCheckBox.Checked := PurgeDataRequested;
  DeleteDataDescription := TNewStaticText.Create(UninstallProgressForm);
  DeleteDataDescription.Parent := UninstallProgressForm;
  DeleteDataDescription.Left := DeleteDataCheckBox.Left + ScaleX(20);
  DeleteDataDescription.Top := DeleteDataCheckBox.Top + DeleteDataCheckBox.Height;
  DeleteDataDescription.Width := DeleteDataCheckBox.Width - ScaleX(20);
  DeleteDataDescription.AutoSize := False;
  DeleteDataDescription.WordWrap := True;
  DeleteDataDescription.Caption := CustomMessage('DeleteDataHelp');
  DeleteDataDescription.FocusControl := DeleteDataCheckBox;
  DeleteDataDescription.AdjustHeight;
end;

function ShouldPurgeData(): Boolean;
begin
  Result := PurgeDataRequested or
            ((DeleteDataCheckBox <> nil) and DeleteDataCheckBox.Checked);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep <> usUninstall then
    Exit;

  { The application owns its per-user startup preference. Always remove only
    DropSpace's value; never touch other programs in the Run key. }
  RegDeleteValue(HKCU, StartupKey, 'DropSpace');

  { Capture the interactive choice while its control is still alive. }
  if (DeleteDataCheckBox <> nil) and DeleteDataCheckBox.Checked then
    PurgeDataRequested := True;

  if not ShouldPurgeData() then Exit;

  if not ClearLocalData() then
    RaiseException(CustomMessage('DeleteDataFailed'));
end;
