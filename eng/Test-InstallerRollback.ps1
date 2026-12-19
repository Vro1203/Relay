#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$WorkingDirectory,
    [string]$CompilerPath = (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not (Test-Path -LiteralPath $CompilerPath -PathType Leaf)) {
    throw "Inno Setup compiler not found: $CompilerPath"
}
if (-not (Test-Path -LiteralPath $WorkingDirectory -PathType Container)) {
    throw "Working directory not found: $WorkingDirectory"
}
$testRoot = Join-Path ([IO.Path]::GetFullPath($WorkingDirectory)) ('installer-rollback-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($testRoot) | Out-Null
try {
    $installerPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'installer\RELAY.iss'
    $buildPath = Join-Path $PSScriptRoot 'Build-Distribution.ps1'
    $tokens = $null
    $errors = $null
    $buildAst = [Management.Automation.Language.Parser]::ParseFile($buildPath, [ref]$tokens, [ref]$errors)
    if ($errors.Count -gt 0) { throw 'The distribution build script contains parser errors.' }
    $manifestFunction = $buildAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'New-InstallerPayloadManifest'
    }, $true)
    if (-not $manifestFunction) { throw 'The distribution manifest generator could not be located.' }
    . ([scriptblock]::Create($manifestFunction.Extent.Text))
    $publishRoot = Join-Path $testRoot 'publish'
    $nestedDirectory = Join-Path $publishRoot 'sub'
    [IO.Directory]::CreateDirectory($nestedDirectory) | Out-Null
    [IO.File]::WriteAllText((Join-Path $publishRoot 'Relay.App.exe'), 'fixture')
    [IO.File]::WriteAllText((Join-Path $nestedDirectory 'library.dll'), 'fixture')
    $unicodeFileName = ([char]0x017C).ToString() + '.dll'
    [IO.File]::WriteAllText((Join-Path $nestedDirectory $unicodeFileName), 'unicode fixture')
    $payloadManifestPath = Join-Path $testRoot 'RELAY-Installer-Payload.txt'
    $payloadHashesPath = Join-Path $testRoot 'RELAY-Installer-Hashes.txt'
    $noticePath = Join-Path $testRoot 'THIRD-PARTY-NOTICES.txt'
    [IO.File]::WriteAllText($noticePath, 'fixture notices')
    New-InstallerPayloadManifest -PublishDirectory $publishRoot -ManifestPath $payloadManifestPath `
        -HashesPath $payloadHashesPath -NoticePath $noticePath
    $payloadPaths = @([IO.File]::ReadAllLines($payloadManifestPath))
    if ($payloadPaths.Count -ne 4 -or $payloadPaths -notcontains 'Relay.App.exe' -or
        $payloadPaths -notcontains 'sub\library.dll' -or
        $payloadPaths -notcontains ('sub\' + $unicodeFileName) -or
        $payloadPaths -notcontains 'Licenses\THIRD-PARTY-NOTICES.txt') {
        throw 'The build-time payload manifest did not contain exactly the expected relative paths.'
    }
    $reservedPath = Join-Path $publishRoot 'unins000.dat'
    [IO.File]::WriteAllText($reservedPath, 'fixture')
    $rejected = $false
    try {
        New-InstallerPayloadManifest -PublishDirectory $publishRoot -ManifestPath $payloadManifestPath `
            -HashesPath $payloadHashesPath -NoticePath $noticePath
    }
    catch { $rejected = $true }
    [IO.File]::Delete($reservedPath)
    if (-not $rejected) { throw 'The payload manifest accepted an installer-owned filename.' }
    $source = [IO.File]::ReadAllText($installerPath)
    $start = $source.IndexOf('function GetFileAttributes(', [StringComparison]::Ordinal)
    $end = $source.IndexOf('function PrepareToInstall(', [StringComparison]::Ordinal)
    if ($start -lt 0 -or $end -le $start) {
        throw 'Could not locate the installer rollback functions.'
    }
    $functions = $source.Substring($start, $end - $start)
    $harness = @'
[Setup]
AppName=Relay rollback regression
AppVersion=1.0
DefaultDirName={tmp}\RelayRollbackRegression
PrivilegesRequired=lowest
Uninstallable=no
OutputBaseFilename=rollback-regression

[Files]
Source: "@MANIFEST@"; Flags: dontcopy

[Code]
'@ + "`r`n" + $functions + @'

procedure Require(Condition: Boolean; const MessageText: String);
begin
  if not Condition then
    RaiseException(MessageText);
end;

function EvidenceRejected(const InstallDirectory, TransactionDirectory: String): Boolean;
begin
  Result := False;
  try
    CaptureOriginalEvidence(InstallDirectory, TransactionDirectory, 'a.txt');
  except
    Result := True;
  end;
end;

procedure TestCapture(const Root: String);
var
  InstallDirectory, TransactionDirectory, BackupPath, OriginalPath: String;
begin
  InstallDirectory := AddBackslash(Root) + 'capture\installation';
  TransactionDirectory := AddBackslash(Root) + 'capture\transaction';
  Require(ForceDirectories(InstallDirectory) and
    ForceDirectories(AddBackslash(TransactionDirectory) + 'files'),
    'Could not create capture fixture.');
  OriginalPath := AddBackslash(InstallDirectory) + 'a.txt';
  BackupPath := AddBackslash(TransactionDirectory) + 'files\a.txt';
  Require(SaveStringToFile(OriginalPath, 'original', False) and
    SaveStringToFile(BackupPath, 'original', False), 'Could not create capture files.');
  Require(CompareText(CaptureOriginalEvidence(InstallDirectory, TransactionDirectory, 'a.txt'),
    GetSHA256OfFile(OriginalPath)) = 0, 'Matching original evidence was rejected.');
  Require(DeleteFile(BackupPath) and EvidenceRejected(InstallDirectory, TransactionDirectory),
    'An incomplete initial backup was accepted.');
  Require(SaveStringToFile(BackupPath, 'different', False) and
    EvidenceRejected(InstallDirectory, TransactionDirectory), 'A mismatched initial backup was accepted.');
  Require(DeleteFile(OriginalPath) and EvidenceRejected(InstallDirectory, TransactionDirectory),
    'A removed original was accepted.');
  Require(DeleteFile(BackupPath) and
    (CaptureOriginalEvidence(InstallDirectory, TransactionDirectory, 'a.txt') = 'absent'),
    'An absent original was not recorded.');
end;

procedure TestCase(const Root, Name, Mode: String);
var
  TransactionDirectory, InstallDirectory, BackupDirectory, A, B: String;
  State, Files, Originals, Installed: TArrayOfString;
  InitialA, InitialB: String;
  Recovered: Boolean;
begin
  TransactionDirectory := AddBackslash(Root) + Name + '\transaction';
  InstallDirectory := AddBackslash(Root) + Name + '\installation';
  BackupDirectory := AddBackslash(TransactionDirectory) + 'files';
  Require(ForceDirectories(BackupDirectory) and ForceDirectories(InstallDirectory),
    'Could not create fixture directories.');
  A := AddBackslash(InstallDirectory) + 'a.txt';
  B := AddBackslash(InstallDirectory) + 'b.txt';
  Require(SaveStringToFile(A, 'new-a', False) and
    SaveStringToFile(B, 'new-b', False) and
    SaveStringToFile(AddBackslash(BackupDirectory) + 'a.txt', 'old-a', False),
    'Could not create fixture files.');
  InitialA := GetSHA256OfFile(A);
  InitialB := GetSHA256OfFile(B);
  SetArrayLength(Installed, 2);
  Installed[0] := InitialA;
  Installed[1] := InitialB;
  if Mode = 'unknown' then
    Installed[1] := 'unverified';
  SetArrayLength(Files, 2);
  Files[0] := 'a.txt';
  Files[1] := 'b.txt';
  SetArrayLength(Originals, 2);
  Originals[0] := GetSHA256OfFile(AddBackslash(BackupDirectory) + 'a.txt');
  if Mode = 'valid' then
    Originals[1] := 'absent'
  else
  begin
    Require(SaveStringToFile(AddBackslash(BackupDirectory) + 'b.txt', 'old-b', False),
      'Could not create second fixture backup.');
    Originals[1] := GetSHA256OfFile(AddBackslash(BackupDirectory) + 'b.txt');
  end;
  SetArrayLength(State, 2);
  State[0] := 'pending';
  State[1] := InstallDirectory;
  Require(SaveStringsToUTF8FileWithoutBOM(AddBackslash(TransactionDirectory) + 'state.txt', State, False) and
    SaveStringsToUTF8FileWithoutBOM(AddBackslash(TransactionDirectory) + 'files.txt', Files, False),
    'Could not write fixture state.');
  if Mode <> 'legacy' then
    Require(SaveStringsToUTF8FileWithoutBOM(AddBackslash(TransactionDirectory) + 'originals.txt', Originals, False) and
      SaveStringsToUTF8FileWithoutBOM(AddBackslash(TransactionDirectory) + 'installed.txt', Installed, False),
      'Could not write fixture integrity manifest.');
  if Mode = 'missing' then
    Require(DeleteFile(AddBackslash(BackupDirectory) + 'b.txt'), 'Could not remove fixture backup.');
  if Mode = 'corrupt' then
    Require(SaveStringToFile(AddBackslash(BackupDirectory) + 'b.txt', 'corrupted', False),
      'Could not corrupt fixture backup.');
  if Mode = 'modified' then
  begin
    Require(SaveStringToFile(B, 'user modified', False), 'Could not modify fixture destination.');
    InitialB := GetSHA256OfFile(B);
  end;
  Recovered := RestorePendingTransaction(TransactionDirectory);
  if Mode = 'valid' then
  begin
    Require(Recovered and FileExists(A) and not FileExists(B) and
      (CompareText(GetSHA256OfFile(A), Originals[0]) = 0) and not DirExists(TransactionDirectory),
      'Valid rollback failed.');
  end
  else
    Require(not Recovered and DirExists(TransactionDirectory) and FileExists(A) and FileExists(B) and
      (GetSHA256OfFile(A) = InitialA) and (GetSHA256OfFile(B) = InitialB),
      'Unsafe rollback changed files or discarded its recovery data.');
end;

function InitializeSetup(): Boolean;
var
  Root, MessageText: String;
  Payload: TArrayOfString;
  Index: Integer;
  UnicodePathFound: Boolean;
begin
  Result := False;
  Root := '@ROOT@';
  try
    ExtractTemporaryFile('RELAY-Installer-Payload.txt');
    Require(LoadStringsFromFile(ExpandConstant('{tmp}\RELAY-Installer-Payload.txt'), Payload) and
      (GetArrayLength(Payload) = 4) and (Payload[0] = 'Relay.App.exe') and
      (Payload[3] = 'Licenses\THIRD-PARTY-NOTICES.txt'),
      'The packaged payload manifest could not be read on the target.');
    UnicodePathFound := False;
    for Index := 0 to GetArrayLength(Payload) - 1 do
      if Payload[Index] = 'sub\@UNICODE@' then
        UnicodePathFound := True;
    Require(UnicodePathFound, 'The packaged manifest did not preserve the Unicode file name.');
    TestCapture(Root);
    TestCase(Root, 'missing', 'missing');
    TestCase(Root, 'corrupt', 'corrupt');
    TestCase(Root, 'legacy', 'legacy');
    TestCase(Root, 'modified', 'modified');
    TestCase(Root, 'unknown', 'unknown');
    TestCase(Root, 'valid', 'valid');
    MessageText := 'PASS';
  except
    MessageText := 'FAIL: ' + GetExceptionMessage;
  end;
  SaveStringToFile(AddBackslash(Root) + 'result.txt', MessageText, False);
end;
'@
    $harness = $harness.Replace('@ROOT@', $testRoot.Replace("'", "''")).
        Replace('@MANIFEST@', $payloadManifestPath).Replace('@UNICODE@', $unicodeFileName)
    $scriptPath = Join-Path $testRoot 'rollback-regression.iss'
    [IO.File]::WriteAllText($scriptPath, $harness, [Text.UTF8Encoding]::new($true))
    & $CompilerPath /Q "/O$testRoot" $scriptPath
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup regression harness compilation failed: $LASTEXITCODE" }
    $process = Start-Process -FilePath (Join-Path $testRoot 'rollback-regression.exe') `
        -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -PassThru -Wait
    $resultPath = Join-Path $testRoot 'result.txt'
    if (-not (Test-Path -LiteralPath $resultPath -PathType Leaf)) {
        throw "Rollback regression did not write its result; process exit code: $($process.ExitCode)."
    }
    $result = [IO.File]::ReadAllText($resultPath).Trim()
    if ($result -cne 'PASS') { throw $result }

    $codeStart = $source.IndexOf('[Code]', [StringComparison]::Ordinal)
    $codeEnd = $source.IndexOf('procedure CurStepChanged(', [StringComparison]::Ordinal)
    if ($codeStart -lt 0 -or $codeEnd -le $codeStart) {
        throw 'Could not locate the production installer preparation code.'
    }
    $productionCode = $source.Substring($codeStart + '[Code]'.Length, $codeEnd - $codeStart - '[Code]'.Length)
    $rollbackBase = Join-Path $testRoot 'integration-rollback'
    $productionRollbackExpression = "ExpandConstant('{localappdata}\RELAY-Setup-Rollback')"
    if ([regex]::Matches($productionCode, [regex]::Escape($productionRollbackExpression)).Count -ne 1) {
        throw 'The production rollback location could not be redirected unambiguously to the isolated fixture.'
    }
    $productionCode = $productionCode.Replace(
        $productionRollbackExpression,
        ("'" + $rollbackBase.Replace("'", "''") + "'"))
    $installRoot = Join-Path $testRoot ('integration-installation-' + ([char]0x017C))
    [IO.Directory]::CreateDirectory($installRoot) | Out-Null
    $originalFile = Join-Path $installRoot 'Relay.App.exe'
    [IO.File]::WriteAllText($originalFile, 'old fixture')
    $originalHash = (Get-FileHash -LiteralPath $originalFile -Algorithm SHA256).Hash
    $integration = @'
[Setup]
AppId=RelayRollbackRegression-@ID@
AppName=Relay rollback regression
AppVersion=1.0
DefaultDirName={tmp}\RelayRollbackRegression
PrivilegesRequired=lowest
Uninstallable=no
OutputBaseFilename=rollback-integration

[Files]
Source: "@MANIFEST@"; Flags: dontcopy
Source: "@HASHES@"; Flags: dontcopy
Source: "@PUBLISH@\Relay.App.exe"; DestDir: "{app}"
Source: "@PUBLISH@\sub\library.dll"; DestDir: "{app}\sub"
Source: "@PUBLISH@\sub\@UNICODE@"; DestDir: "{app}\sub"
Source: "@NOTICE@"; DestDir: "{app}\Licenses"

[Code]
'@ + $productionCode + @'
procedure CurStepChanged(CurStep: TSetupStep);
var
  MessageText, AppDirectory: String;
begin
  if CurStep <> ssPostInstall then
    Exit;
  MessageText := 'FAIL: rollback integration did not finish.';
  try
    AppDirectory := ExpandConstant('{app}');
    if not RestorePendingTransaction(RollbackDirectory) then
      RaiseException('The production transaction could not be restored.');
    if (CompareText(GetSHA256OfFile(AddBackslash(AppDirectory) + 'Relay.App.exe'), '@ORIGINALHASH@') <> 0) or
      FileExists(AddBackslash(AppDirectory) + 'sub\library.dll') or
      FileExists(AddBackslash(AppDirectory) + 'sub\@UNICODE@') or
      FileExists(AddBackslash(AppDirectory) + 'Licenses\THIRD-PARTY-NOTICES.txt') then
      RaiseException('The production manifest did not restore all fixture paths.');
    MessageText := 'PASS';
  except
    MessageText := 'FAIL: ' + GetExceptionMessage;
  end;
  SaveStringToFile('@RESULT@', MessageText, False);
  Abort;
end;
'@
    $integrationResult = Join-Path $testRoot 'integration-result.txt'
    $integration = $integration.Replace('@ID@', [Guid]::NewGuid().ToString('N')).
        Replace('@MANIFEST@', $payloadManifestPath).
        Replace('@HASHES@', $payloadHashesPath).
        Replace('@PUBLISH@', $publishRoot).
        Replace('@UNICODE@', $unicodeFileName).
        Replace('@NOTICE@', $noticePath).
        Replace('@ORIGINALHASH@', $originalHash).
        Replace('@RESULT@', $integrationResult.Replace("'", "''"))
    $integrationPath = Join-Path $testRoot 'rollback-integration.iss'
    [IO.File]::WriteAllText($integrationPath, $integration, [Text.UTF8Encoding]::new($true))
    & $CompilerPath /Q "/O$testRoot" $integrationPath
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup integration compilation failed: $LASTEXITCODE" }
    $integrationLog = Join-Path $testRoot 'integration.log'
    $process = Start-Process -FilePath (Join-Path $testRoot 'rollback-integration.exe') `
        -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
            "/DIR=`"$installRoot`"", "/LOG=`"$integrationLog`"" -PassThru -Wait
    if (-not (Test-Path -LiteralPath $integrationResult -PathType Leaf)) {
        $log = if (Test-Path -LiteralPath $integrationLog -PathType Leaf) {
            [IO.File]::ReadAllText($integrationLog)
        } else { 'No installer log was written.' }
        throw "Production installer integration did not complete (exit $($process.ExitCode)): $log"
    }
    $result = [IO.File]::ReadAllText($integrationResult).Trim()
    if ($result -cne 'PASS') { throw $result }

    $crashRoot = Join-Path $testRoot ('interrupted-installation-' + ([char]0x017C))
    [IO.Directory]::CreateDirectory($crashRoot) | Out-Null
    $crashOriginal = Join-Path $crashRoot 'Relay.App.exe'
    [IO.File]::WriteAllText($crashOriginal, 'original before interruption')
    $crashOriginalHash = (Get-FileHash -LiteralPath $crashOriginal -Algorithm SHA256).Hash
    $marker = Join-Path $testRoot 'interrupted-ready.txt'
    $eventIndex = $integration.IndexOf('procedure CurStepChanged(', [StringComparison]::Ordinal)
    if ($eventIndex -lt 0) { throw 'The fixture installation event could not be located.' }
    $crashSource = $integration.Substring(0, $eventIndex) + @'
function GetCurrentProcessId(): Cardinal;
  external 'GetCurrentProcessId@kernel32.dll stdcall';

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    if not SaveStringToFile('@MARKER@', IntToStr(GetCurrentProcessId()), False) then
      RaiseException('Could not write the interruption marker.');
    while True do
      Sleep(1000);
  end;
end;
'@
    $crashSource = $crashSource.Replace('@MARKER@', $marker.Replace("'", "''")).
        Replace('OutputBaseFilename=rollback-integration', 'OutputBaseFilename=rollback-interrupted')
    $crashScript = Join-Path $testRoot 'rollback-interrupted.iss'
    [IO.File]::WriteAllText($crashScript, $crashSource, [Text.UTF8Encoding]::new($true))
    & $CompilerPath /Q "/O$testRoot" $crashScript
    if ($LASTEXITCODE -ne 0) { throw "Interrupted installer fixture compilation failed: $LASTEXITCODE" }
    $crashExecutable = Join-Path $testRoot 'rollback-interrupted.exe'
    $crashProcess = Start-Process -FilePath $crashExecutable `
        -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/DIR=`"$crashRoot`"" -PassThru
    try {
        $deadline = [DateTime]::UtcNow.AddMinutes(2)
        do {
            $crashProcess.Refresh()
            if ($crashProcess.HasExited) { throw "Installer fixture exited before interruption: $($crashProcess.ExitCode)" }
            if (Test-Path -LiteralPath $marker -PathType Leaf) { break }
            Start-Sleep -Milliseconds 250
        } while ([DateTime]::UtcNow -lt $deadline)
        if (-not (Test-Path -LiteralPath $marker -PathType Leaf)) {
            throw 'The installer fixture did not reach the interruption point.'
        }
        $workerId = 0
        if (-not [int]::TryParse([IO.File]::ReadAllText($marker).Trim(), [ref]$workerId) -or $workerId -le 0) {
            throw 'The installer fixture worker marker is invalid.'
        }
        $worker = Get-CimInstance Win32_Process -Filter "ProcessId=$workerId" -ErrorAction Stop
        if (-not $worker -or $worker.ParentProcessId -ne $crashProcess.Id -or
            -not $worker.ExecutablePath.EndsWith('\rollback-interrupted.tmp', [StringComparison]::OrdinalIgnoreCase) -or
            -not $worker.CommandLine.Contains($testRoot)) {
            throw 'The installer fixture worker identity changed; refusing to terminate it.'
        }
        Stop-Process -Id $workerId -ErrorAction Stop
        if (-not $crashProcess.WaitForExit(30000)) {
            throw 'The installer fixture launcher did not exit after its worker stopped.'
        }
    }
    finally {
        $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($crashProcess.Id)" -ErrorAction Stop)
        foreach ($child in $children) {
            if ($child.ExecutablePath -and $child.CommandLine -and
                $child.ExecutablePath.EndsWith('\rollback-interrupted.tmp', [StringComparison]::OrdinalIgnoreCase) -and
                $child.CommandLine.Contains($testRoot)) {
                Stop-Process -Id $child.ProcessId -ErrorAction Stop
                Wait-Process -Id $child.ProcessId -ErrorAction SilentlyContinue
            }
        }
        $crashProcess.Refresh()
        if (-not $crashProcess.HasExited) {
            $liveProcess = Get-Process -Id $crashProcess.Id -ErrorAction Stop
            if ([string]::Equals($liveProcess.Path, $crashExecutable, [StringComparison]::OrdinalIgnoreCase) -and
                $liveProcess.StartTime -eq $crashProcess.StartTime) {
                Stop-Process -Id $crashProcess.Id -ErrorAction Stop
                $crashProcess.WaitForExit()
            }
            else {
                throw 'The installer fixture process identity changed during cleanup.'
            }
        }
    }
    $prepareSignature = 'function PrepareToInstall(var NeedsRestart: Boolean): String;'
    if ([regex]::Matches($productionCode, [regex]::Escape($prepareSignature)).Count -ne 1) {
        throw 'The production installer preparation function could not be instrumented unambiguously.'
    }
    $recoveryCode = $productionCode.Replace($prepareSignature,
        'function PrepareToInstallOriginal(var NeedsRestart: Boolean): String;')
    $recoveryResult = Join-Path $testRoot 'interrupted-recovery-result.txt'
    $recoveryEvent = @'
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  MessageText, AppDirectory: String;
begin
  MessageText := 'FAIL: interrupted recovery did not finish.';
  try
    Result := PrepareToInstallOriginal(NeedsRestart);
    if Result <> '' then
      RaiseException(Result);
    AppDirectory := ExpandConstant('{app}');
    if (CompareText(GetSHA256OfFile(AddBackslash(AppDirectory) + 'Relay.App.exe'), '@ORIGINALHASH@') <> 0) or
      FileExists(AddBackslash(AppDirectory) + 'sub\library.dll') or
      FileExists(AddBackslash(AppDirectory) + 'sub\@UNICODE@') or
      FileExists(AddBackslash(AppDirectory) + 'Licenses\THIRD-PARTY-NOTICES.txt') then
      RaiseException('The interrupted installation was not fully recovered.');
    if not RestorePendingTransaction(RollbackDirectory) then
      RaiseException('The second fixture transaction could not be safely discarded.');
    MessageText := 'PASS';
  except
    MessageText := 'FAIL: ' + GetExceptionMessage;
  end;
  SaveStringToFile('@RESULT@', MessageText, False);
  Abort;
end;
'@
    $recoveryEvent = $recoveryEvent.Replace('@ORIGINALHASH@', $crashOriginalHash).
        Replace('@UNICODE@', $unicodeFileName).
        Replace('@RESULT@', $recoveryResult.Replace("'", "''"))
    $codeSection = $integration.IndexOf('[Code]', [StringComparison]::Ordinal)
    if ($codeSection -lt 0) { throw 'The fixture code section could not be located.' }
    $recoverySource = $integration.Substring(0, $codeSection + '[Code]'.Length) +
        $recoveryCode + $recoveryEvent
    $recoverySource = $recoverySource.Replace(
        'OutputBaseFilename=rollback-integration', 'OutputBaseFilename=rollback-recovery')
    $recoveryScript = Join-Path $testRoot 'rollback-recovery.iss'
    [IO.File]::WriteAllText($recoveryScript, $recoverySource, [Text.UTF8Encoding]::new($true))
    & $CompilerPath /Q "/O$testRoot" $recoveryScript
    if ($LASTEXITCODE -ne 0) { throw "Installer recovery fixture compilation failed: $LASTEXITCODE" }
    $recoveryProcess = Start-Process -FilePath (Join-Path $testRoot 'rollback-recovery.exe') `
        -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/DIR=`"$crashRoot`"" -PassThru -Wait
    if (-not (Test-Path -LiteralPath $recoveryResult -PathType Leaf)) {
        throw "The interrupted installer recovery did not write its result (exit $($recoveryProcess.ExitCode))."
    }
    $result = [IO.File]::ReadAllText($recoveryResult).Trim()
    if ($result -cne 'PASS') { throw $result }
    Write-Output 'PASS: production installer preparation and rollback recover verified fixtures, including an interrupted installer.'
}
finally {
    if (Test-Path -LiteralPath $testRoot -PathType Container) {
        Remove-Item -LiteralPath $testRoot -Recurse -Force -ErrorAction Stop
    }
}
