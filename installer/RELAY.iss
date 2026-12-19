[Setup]
AppId={{A85A854D-7F0D-43DC-A93D-C9AD83CC872D}}
AppName=RELAY
AppVersion={#AppVersion}
AppVerName=RELAY {#AppVersion}
DefaultDirName={localappdata}\Programs\RELAY
DefaultGroupName=RELAY
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.26200
Uninstallable=yes
UninstallDisplayName=RELAY {#AppVersion}
UninstallDisplayIcon={app}\Relay.App.exe
CloseApplications=yes
CloseApplicationsFilter=Relay.App.exe
RestartApplications=no
SetupLogging=yes
SetupIconFile={#RepoRoot}\Relay.App\Assets\relay-icon.ico
WizardStyle=modern dark
Compression=lzma2/ultra64
SolidCompression=yes
OutputDir={#PackageDir}
OutputBaseFilename=RELAY-{#AppVersion}-Setup-win-x64
VersionInfoVersion={#AppFileVersion}
VersionInfoProductName=RELAY
VersionInfoDescription=RELAY Windows x64 installer
VersionInfoProductVersion={#AppVersion}

[Tasks]
Name: "desktopicon"; Description: "Utwórz skrót na pulpicie"; GroupDescription: "Dodatkowe skróty:"; Flags: unchecked

[Files]
Source: "{#PackageDir}\RELAY-Installer-Payload.txt"; Flags: dontcopy
Source: "{#PackageDir}\RELAY-Installer-Hashes.txt"; Flags: dontcopy
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PackageDir}\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}\Licenses"; Flags: ignoreversion

[Icons]
Name: "{group}\RELAY"; Filename: "{app}\Relay.App.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\RELAY"; Filename: "{app}\Relay.App.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\Relay.App.exe"; Description: "Uruchom RELAY"; WorkingDir: "{app}"; Flags: postinstall nowait skipifsilent

[Messages]
ConfirmUninstall=Odinstalowanie RELAY nie wyłącza aktywnych modów ani nie przywraca plików gier. Przed kontynuacją użyj funkcji wyłączania i przywracania w RELAY. Czy usunąć tylko program i skróty?

[Code]
var
  RollbackDirectory: String;
  RollbackPrepared: Boolean;
  SetupCompleted: Boolean;

function GetFileAttributes(lpFileName: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function IsSafeRelativePath(const RelativePath: String): Boolean;
begin
  Result := (RelativePath <> '') and
    (RelativePath[1] <> '\') and
    (Pos(':', RelativePath) = 0) and
    (Pos('..', RelativePath) = 0);
end;
function IsSafeDirectoryTree(const Directory: String): Boolean;
var
  FindRec: TFindRec;
  ItemPath: String;
begin
  Result := True;
  if not DirExists(Directory) then
    Exit;
  if GetFileAttributes(Directory) and FILE_ATTRIBUTE_REPARSE_POINT <> 0 then
  begin
    Result := False;
    Exit;
  end;
  if FindFirst(AddBackslash(Directory) + '*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          ItemPath := AddBackslash(Directory) + FindRec.Name;
          if FindRec.Attributes and FILE_ATTRIBUTE_REPARSE_POINT <> 0 then
          begin
            Result := False;
            Exit;
          end;
          if FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0 then
            if not IsSafeDirectoryTree(ItemPath) then
            begin
              Result := False;
              Exit;
            end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;
procedure CopyDirectoryTree(const SourceDirectory, DestinationDirectory: String);
var
  FindRec: TFindRec;
  SourcePath: String;
  DestinationPath: String;
begin
  if not ForceDirectories(DestinationDirectory) then
    RaiseException('Could not create the application rollback directory.');
  if FindFirst(AddBackslash(SourceDirectory) + '*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          if FindRec.Attributes and FILE_ATTRIBUTE_REPARSE_POINT <> 0 then
            RaiseException('Reparse points are not allowed in an installation directory.');
          SourcePath := AddBackslash(SourceDirectory) + FindRec.Name;
          DestinationPath := AddBackslash(DestinationDirectory) + FindRec.Name;
          if FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0 then
            CopyDirectoryTree(SourcePath, DestinationPath)
          else
          begin
            if not CopyFile(SourcePath, DestinationPath, True) then
              RaiseException('Could not create an independent rollback copy of an application file.');
            if GetSHA256OfFile(SourcePath) <> GetSHA256OfFile(DestinationPath) then
              RaiseException('An application rollback copy failed SHA-256 verification.');
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function CaptureOriginalEvidence(
  const InstallDirectory, RollbackDirectory, RelativePath: String): String;
var
  OriginalPath: String;
  BackupPath: String;
  OriginalExists: Boolean;
  BackupExists: Boolean;
begin
  OriginalPath := AddBackslash(InstallDirectory) + RelativePath;
  BackupPath := AddBackslash(RollbackDirectory) + 'files\' + RelativePath;
  OriginalExists := FileExists(OriginalPath);
  BackupExists := FileExists(BackupPath);
  if OriginalExists <> BackupExists then
    RaiseException('The application changed or its rollback copy is incomplete.');
  if not OriginalExists then
    Result := 'absent'
  else
  begin
    Result := GetSHA256OfFile(BackupPath);
    if CompareText(GetSHA256OfFile(OriginalPath), Result) <> 0 then
      RaiseException('An application file does not match its rollback copy.');
  end;
end;

function RestorePendingTransaction(const TransactionDirectory: String): Boolean;
var
  State: TArrayOfString;
  Files: TArrayOfString;
  Originals: TArrayOfString;
  Installed: TArrayOfString;
  Index: Integer;
  InstallDirectory: String;
  RelativePath: String;
  BackupPath: String;
  DestinationPath: String;
  DestinationHash: String;
begin
  Result := False;
  if not IsSafeDirectoryTree(TransactionDirectory) then
    Exit;
  if FileExists(AddBackslash(TransactionDirectory) + 'committed.flag') then
  begin
    Result := DelTree(TransactionDirectory, True, True, True);
    Exit;
  end;
  if not LoadStringsFromFile(AddBackslash(TransactionDirectory) + 'state.txt', State) or
    (GetArrayLength(State) < 2) or (State[0] <> 'pending') then
    Exit;
  if not IsSafeDirectoryTree(State[1]) then
    Exit;
  if not LoadStringsFromFile(AddBackslash(TransactionDirectory) + 'files.txt', Files) then
    Exit;
  if not LoadStringsFromFile(AddBackslash(TransactionDirectory) + 'originals.txt', Originals) or
    (GetArrayLength(Originals) <> GetArrayLength(Files)) then
    Exit;
  if not LoadStringsFromFile(AddBackslash(TransactionDirectory) + 'installed.txt', Installed) or
    (GetArrayLength(Installed) <> GetArrayLength(Files)) then
    Exit;
  InstallDirectory := State[1];
  for Index := 0 to GetArrayLength(Files) - 1 do
  begin
    RelativePath := Files[Index];
    if not IsSafeRelativePath(RelativePath) then
      Exit;
    BackupPath := AddBackslash(TransactionDirectory) + 'files\' + RelativePath;
    if Originals[Index] = 'absent' then
    begin
      if FileExists(BackupPath) then
        Exit;
    end
    else if (Length(Originals[Index]) <> 64) or not FileExists(BackupPath) then
      Exit
    else if CompareText(GetSHA256OfFile(BackupPath), Originals[Index]) <> 0 then
      Exit;
    if (Installed[Index] <> 'unverified') and (Length(Installed[Index]) <> 64) then
      Exit;
    DestinationPath := AddBackslash(InstallDirectory) + RelativePath;
    if FileExists(DestinationPath) then
    begin
      DestinationHash := GetSHA256OfFile(DestinationPath);
      if ((Originals[Index] = 'absent') or
          (CompareText(DestinationHash, Originals[Index]) <> 0)) and
         ((Installed[Index] = 'unverified') or
          (CompareText(DestinationHash, Installed[Index]) <> 0)) then
        Exit;
    end;
  end;
  for Index := 0 to GetArrayLength(Files) - 1 do
  begin
    RelativePath := Files[Index];
    BackupPath := AddBackslash(TransactionDirectory) + 'files\' + RelativePath;
    DestinationPath := AddBackslash(InstallDirectory) + RelativePath;
    if Originals[Index] <> 'absent' then
    begin
      if not ForceDirectories(ExtractFileDir(DestinationPath)) or
        not CopyFile(BackupPath, DestinationPath, False) then
        Exit;
      if CompareText(GetSHA256OfFile(DestinationPath), Originals[Index]) <> 0 then
        Exit;
    end
    else if FileExists(DestinationPath) and not DeleteFile(DestinationPath) then
      Exit;
  end;
  Result := DelTree(TransactionDirectory, True, True, True);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  InstallDirectory: String;
  RollbackBase: String;
  State: TArrayOfString;
  Files: TArrayOfString;
  Originals: TArrayOfString;
  Installed: TArrayOfString;
  Index: Integer;
begin
  Result := '';
  RollbackPrepared := False;
  SetupCompleted := False;
  RollbackBase := ExpandConstant('{localappdata}\RELAY-Setup-Rollback');
  RollbackDirectory := AddBackslash(RollbackBase) + 'Active';
  InstallDirectory := ExpandConstant('{app}');
  if (Length(InstallDirectory) = 3) and (InstallDirectory[2] = ':') then
  begin
    Result := 'A drive root cannot be used as the RELAY installation folder.';
    Exit;
  end;
  if CompareText(InstallDirectory, ExpandConstant('{win}')) = 0 then
  begin
    Result := 'The Windows system folder cannot be used as the RELAY installation folder.';
    Exit;
  end;
  if (CompareText(InstallDirectory, RollbackBase) = 0) or
    (Pos(AddBackslash(InstallDirectory), AddBackslash(RollbackBase)) = 1) or
    (Pos(AddBackslash(RollbackBase), AddBackslash(InstallDirectory)) = 1) then
  begin
    Result := 'The selected installation folder conflicts with the application rollback folder.';
    Exit;
  end;

  if DirExists(RollbackDirectory) then
  begin
    if not RestorePendingTransaction(RollbackDirectory) then
    begin
      Result := 'A previous installation did not finish and could not be recovered. The prior application backup was preserved at: ' + RollbackDirectory;
      Exit;
    end;
  end;

  try
    if DirExists(InstallDirectory) and not IsSafeDirectoryTree(InstallDirectory) then
    begin
      Result := 'The selected installation folder contains a reparse point and cannot be safely updated.';
      Exit;
    end;
    if not ForceDirectories(AddBackslash(RollbackDirectory) + 'files') then
    begin
      Result := 'The per-user application rollback folder could not be created.';
      Exit;
    end;
    if DirExists(InstallDirectory) then
      CopyDirectoryTree(InstallDirectory, AddBackslash(RollbackDirectory) + 'files');

    ExtractTemporaryFile('RELAY-Installer-Payload.txt');
    ExtractTemporaryFile('RELAY-Installer-Hashes.txt');
    if not LoadStringsFromFile(ExpandConstant('{tmp}\RELAY-Installer-Payload.txt'), Files) or
      (GetArrayLength(Files) = 0) then
      RaiseException('The embedded application rollback manifest is missing or empty.');
    if not LoadStringsFromFile(ExpandConstant('{tmp}\RELAY-Installer-Hashes.txt'), Installed) or
      (GetArrayLength(Installed) <> GetArrayLength(Files)) then
      RaiseException('The embedded application integrity manifest is missing or incomplete.');
    for Index := 0 to GetArrayLength(Files) - 1 do
      if not IsSafeRelativePath(Files[Index]) or (Length(Installed[Index]) <> 64) then
        RaiseException('The embedded application rollback manifest contains an unsafe path or hash.');
    SetArrayLength(Files, GetArrayLength(Files) + 1);
    Files[GetArrayLength(Files) - 1] := 'unins000.exe';
    SetArrayLength(Installed, GetArrayLength(Installed) + 1);
    Installed[GetArrayLength(Installed) - 1] := 'unverified';
    SetArrayLength(Files, GetArrayLength(Files) + 1);
    Files[GetArrayLength(Files) - 1] := 'unins000.dat';
    SetArrayLength(Installed, GetArrayLength(Installed) + 1);
    Installed[GetArrayLength(Installed) - 1] := 'unverified';
    SetArrayLength(Originals, GetArrayLength(Files));
    for Index := 0 to GetArrayLength(Files) - 1 do
      Originals[Index] := CaptureOriginalEvidence(InstallDirectory, RollbackDirectory, Files[Index]);
    if not SaveStringsToUTF8File(
      AddBackslash(RollbackDirectory) + 'files.txt', Files, False) then
      RaiseException('The application rollback manifest could not be written.');
    if not SaveStringsToUTF8File(
      AddBackslash(RollbackDirectory) + 'originals.txt', Originals, False) then
      RaiseException('The application rollback integrity manifest could not be written.');
    if not SaveStringsToUTF8File(
      AddBackslash(RollbackDirectory) + 'installed.txt', Installed, False) then
      RaiseException('The application payload integrity manifest could not be written.');
    SetArrayLength(State, 2);
    State[0] := 'pending';
    State[1] := InstallDirectory;
    if not SaveStringsToUTF8File(
      AddBackslash(RollbackDirectory) + 'state.txt', State, False) then
      RaiseException('The application rollback state could not be written.');
    RollbackPrepared := True;
  except
    Result := 'The existing installation could not be protected before update. No application files were changed. ' + GetExceptionMessage;
    if DirExists(RollbackDirectory) then
      DelTree(RollbackDirectory, True, True, True);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    if not SaveStringToFile(
      AddBackslash(RollbackDirectory) + 'committed.flag', 'committed', False) then
      RaiseException('The installation could not record its completed state; the previous application will be restored.');
    SetupCompleted := True;
  end;
end;

procedure DeinitializeSetup;
begin
  if not RollbackPrepared then
    Exit;
  if SetupCompleted then
  begin
    if DirExists(RollbackDirectory) and
      not DelTree(RollbackDirectory, True, True, True) then
      MsgBox('RELAY was installed, but temporary recovery files could not be removed. They are retained under the current user''s LocalAppData.', mbInformation, MB_OK);
  end
  else if not RestorePendingTransaction(RollbackDirectory) then
    MsgBox('The installer could not automatically restore the prior application. The verified rollback copy was preserved at: ' + RollbackDirectory, mbCriticalError, MB_OK);
end;