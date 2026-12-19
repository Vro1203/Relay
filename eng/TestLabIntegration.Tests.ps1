#requires -Version 5.1
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$testLabPath = Join-Path $PSScriptRoot 'TestLab.ps1'
$bridgePath = Join-Path $PSScriptRoot 'TestLabBridge.ps1'

function Get-ParsedScript {
    param([string]$Path)
    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($Path, [ref]$tokens, [ref]$errors)
    if ($errors.Count -ne 0) {
        throw "Cannot parse '$Path': $($errors[0].Message)"
    }
    return $ast
}

$labAst = Get-ParsedScript $testLabPath
$bridgeAst = Get-ParsedScript $bridgePath
$managerAst = Get-ParsedScript (Join-Path $PSScriptRoot 'TestLabBridgeManager.ps1')
$startAst = Get-ParsedScript (Join-Path $PSScriptRoot 'TestLabBridgeStart.ps1')
$installAst = Get-ParsedScript (Join-Path $PSScriptRoot 'Install-TestLabAutomation.ps1')
$automationAst = Get-ParsedScript (Join-Path $PSScriptRoot 'TestLabAutomation.ps1')
$isolationAst = Get-ParsedScript (Join-Path $PSScriptRoot 'TestLabVmIsolation.ps1')
$startSource = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'TestLabBridgeStart.ps1') -Raw
$installSource = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Install-TestLabAutomation.ps1') -Raw
$bridgeSource = Get-Content -LiteralPath $bridgePath -Raw
$managerParameterNames = @($managerAst.ParamBlock.Parameters | ForEach-Object {
    $_.Name.VariablePath.UserPath
})
$managerCallStart = $startSource.IndexOf('& $managerScript')
$managerCallEnd = if ($managerCallStart -ge 0) {
    $startSource.IndexOf("`n}", $managerCallStart)
}
if ($managerCallStart -lt 0 -or $managerCallEnd -le $managerCallStart) {
    throw 'The supervisor-to-manager invocation could not be located for parameter-contract validation.'
}
$managerCallSource = $startSource.Substring($managerCallStart, $managerCallEnd - $managerCallStart)
$managerArgumentNames = @([regex]::Matches($managerCallSource, '(?m)^\s+-([A-Za-z][A-Za-z0-9]*)\s+') |
    ForEach-Object { $_.Groups[1].Value })
$unsupportedManagerArguments = @($managerArgumentNames | Where-Object {
    $managerParameterNames -notcontains $_
})
if ($unsupportedManagerArguments.Count -gt 0) {
    throw "Supervisor passes unsupported manager parameter(s): $($unsupportedManagerArguments -join ', ')."
}
Write-Output 'PASS: supervisor-to-manager named arguments match the pinned manager interface.'
foreach ($forbiddenCommand in @(
    'Set-ExecutionPolicy', 'Invoke-Expression', 'Start-Process'
)) {
    if (@($installAst.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and
            $node.GetCommandName() -eq $forbiddenCommand
    }, $true)).Count -gt 0) {
        throw "The administrator installer unexpectedly invokes '$forbiddenCommand'."
    }
}
foreach ($requiredSetting in @(
    '-RunLevel Limited', '-MultipleInstances IgnoreNew', '-RestartCount 3',
    '-AtStartup', '-Password $supervisorPassword', '-User $supervisorAccount',
    'New-LocalUser', 'UserMayNotChangePassword',
    '-Description $supervisorDescription', '$supervisorDescription.Length -gt 48',
    '$supervisorUserName.Length -gt 20', '$taskName.Length -gt 238',
    '$taskDescription.Length -gt 1024', '$arguments.Length -ge 32767',
    'SupervisorSid', 'ClientUserSid', 'Add-LocalGroupMember -SID $hyperVAdminsSid',
    'Set-LocalUser -Name $supervisorUserName -Password $supervisorSecurePassword',
    '-User $supervisorAccount -Password $supervisorPassword',
    'Get-CimInstance -ClassName Win32_Service',
    '-ExecutionPolicy RemoteSigned -File',
    "SupervisorExecutionPolicy = 'RemoteSigned'",
    'Update-ProtectedSupervisorStart', '$previousApprovedStartHash',
    "'RELAY Test Lab 16.4 Supervisor'", 'Remove-InstallerSupervisorAccount',
    'AddBatchLogonRightIfMissing', 'RemoveBatchLogonRight',
    'TASK_ACCESS_AND_BATCH_LOGON_READY',
    '-WorkingDirectory $installRoot', 'Set-ScheduledTask -TaskName $taskName -Action $updatedAction',
    'New-TaskClientRunSecurityDescriptor', 'Test-TaskClientRunSecurityDescriptor',
    'Set-TaskClientRunAccess', 'function Ensure-ScopedDirectoryMetadataAccess',
    '$supervisorMetadataRights = [Security.AccessControl.FileSystemRights]::ReadAttributes -bor',
    'Ensure-ScopedDirectoryMetadataAccess -Path $root -Sid $account.SID',
    'Ensure-ScopedDirectoryMetadataAccess -Path $artifactsRoot -Sid $account.SID',
    'Add-ScopedDirectoryAccess -Path $artifactsRoot -Sid $supervisorSid',
    'StagingMetadataAccessReady = $true', 'RepairStagingAccess',
    "Result = 'STAGING_SOURCE_ACCESS_READY'", 'BridgeRestarted = $false',
    "ClientTaskRights = 'ReadAndRun'", 'SetSecurityDescriptor($updatedDescriptor, 0x10)'
)) {
    if (-not $installSource.Contains($requiredSetting)) {
        throw "The administrator installer lacks required task setting '$requiredSetting'."
    }
}
$stagingRepairIndex = $installSource.IndexOf('if ($RepairStagingAccess) {')
$protectedStartUpdateIndex = $installSource.IndexOf('Update-ProtectedSupervisorStart', $stagingRepairIndex)
if ($stagingRepairIndex -lt 0 -or $protectedStartUpdateIndex -le $stagingRepairIndex) {
    throw 'Staging-only repair must validate the existing task before its separate return path.'
}
$stagingRepairBody = $installSource.Substring(
    $stagingRepairIndex, $protectedStartUpdateIndex - $stagingRepairIndex)
foreach ($forbiddenRepairCommand in @(
    'Set-LocalUser', 'Set-ScheduledTask', 'Register-ScheduledTask',
    'Start-VM', 'Stop-VM', 'Restart-VM', 'Set-TaskClientRunAccess'
)) {
    if ($stagingRepairBody.Contains($forbiddenRepairCommand)) {
        throw "Staging-only repair unexpectedly invokes '$forbiddenRepairCommand'."
    }
}
$grantRunAccessBranchIndex = $installSource.IndexOf('if ($GrantExistingTaskRunAccess -or $RepairStagingAccess) {')
if ($grantRunAccessBranchIndex -lt 0 -or
    -not $installSource.Contains("if (`$GrantExistingTaskRunAccess -and `$task.State -eq 'Running')")) {
    throw 'Staging-only ACL repair must be permitted while the existing supervisor task is running.'
}
$addScopedDirectoryAccess = $installAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Add-ScopedDirectoryAccess'
}, $true)
$ensureScopedDirectoryMetadataAccess = $installAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Ensure-ScopedDirectoryMetadataAccess'
}, $true)
if (-not $addScopedDirectoryAccess -or -not $ensureScopedDirectoryMetadataAccess) {
    throw 'The installer must define the scoped, idempotent staging metadata ACL helpers.'
}
$metadataAclProbeBody = @'
$probePath = Join-Path $env:TEMP ('RelayTestLab-StageAcl-' + [Guid]::NewGuid().ToString('N'))
$created = $false
try {
    $null = New-Item -ItemType Directory -Path $probePath -ErrorAction Stop
    $created = $true
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $expectedRights = [Security.AccessControl.FileSystemRights]::ReadAttributes -bor
        [Security.AccessControl.FileSystemRights]::Traverse
    $firstUpdate = Ensure-ScopedDirectoryMetadataAccess -Path $probePath -Sid $sid
    $secondUpdate = Ensure-ScopedDirectoryMetadataAccess -Path $probePath -Sid $sid
    $acl = Get-Acl -LiteralPath $probePath -ErrorAction Stop
    $explicitRights = [Security.AccessControl.FileSystemRights]0
    foreach ($entry in $acl.Access) {
        $entrySid = $entry.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
        if ($entrySid -eq $sid.Value -and
            $entry.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and
            $entry.InheritanceFlags -eq [Security.AccessControl.InheritanceFlags]::None) {
            $explicitRights = $explicitRights -bor $entry.FileSystemRights
        }
    }
    $writeRights = [Security.AccessControl.FileSystemRights]::ListDirectory -bor
        [Security.AccessControl.FileSystemRights]::WriteData -bor
        [Security.AccessControl.FileSystemRights]::AppendData -bor
        [Security.AccessControl.FileSystemRights]::CreateFiles -bor
        [Security.AccessControl.FileSystemRights]::CreateDirectories -bor
        [Security.AccessControl.FileSystemRights]::Delete
    if ($firstUpdate -ne $true -or $secondUpdate -ne $false -or
        ($explicitRights -band $expectedRights) -ne $expectedRights -or
        ($explicitRights -band $writeRights) -ne [Security.AccessControl.FileSystemRights]0) {
        throw 'Staging metadata access is not narrow and idempotent.'
    }
    Write-Output 'PASS: staging metadata ACL grants only non-inheriting read-attributes/traverse rights and is idempotent.'
}
finally {
    if ($created -and (Test-Path -LiteralPath $probePath -PathType Container)) {
        Remove-Item -LiteralPath $probePath -Force -ErrorAction Stop
    }
}
'@
$metadataAclProbe = [scriptblock]::Create(
    $addScopedDirectoryAccess.Extent.Text + "`r`n" +
    $ensureScopedDirectoryMetadataAccess.Extent.Text + "`r`n" +
    $metadataAclProbeBody)
& $metadataAclProbe
$supervisorDescription = 'RELAY Test Lab 16.4 Supervisor'
if ($supervisorDescription.Length -gt 48 -or
    -not $installSource.Contains("'$supervisorDescription'")) {
    throw 'The local supervisor description must fit the 48-character Windows limit.'
}
$localUserCheckIndex = $installSource.IndexOf('Get-LocalUserIfPresent -Name $supervisorUserName')
$localUserCreateIndex = $installSource.IndexOf('New-LocalUser -Name $supervisorUserName')
$installRootCheckIndex = $installSource.IndexOf("Test-Path -LiteralPath `$installRoot")
$taskCheckIndex = $installSource.IndexOf('Get-ScheduledTaskIfPresent -Name $taskName')
$taskCreateIndex = $installSource.IndexOf('Register-ScheduledTask -TaskName $taskName')
if ($localUserCheckIndex -lt 0 -or $localUserCheckIndex -gt $localUserCreateIndex -or
    $installRootCheckIndex -lt 0 -or $installRootCheckIndex -gt $taskCreateIndex -or
    $taskCheckIndex -lt 0 -or $taskCheckIndex -gt $taskCreateIndex -or
    $installSource.Contains('Register-ScheduledTask -Force') -or
    ([regex]::Matches($installSource, 'Remove-InstallerSupervisorAccount -UserName')).Count -lt 2) {
    throw 'The installer must refuse existing accounts, tasks, or install roots before creating duplicates.'
}
$batchLogonGrantIndex = $installSource.IndexOf(
    '$batchLogonRightAdded = Add-SupervisorBatchLogonRight -Sid $supervisorSid')
if ($batchLogonGrantIndex -lt $localUserCreateIndex -or $batchLogonGrantIndex -gt $taskCreateIndex -or
    -not $installSource.Contains('-RemoveBatchLogonRight $batchLogonRightAdded') -or
    $installSource -notmatch 'SeBatchLogonRight' -or
    $installSource -match 'SeDenyBatchLogonRight|SeServiceLogonRight|secedit\.exe') {
    throw 'Only the supervisor batch-logon right may be granted, and installation failure must roll it back.'
}
$accountRightsInitializer = $installAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Initialize-AccountRightsApi'
}, $true)
if (-not $accountRightsInitializer) {
    throw 'The installer must provide its bounded account-rights API.'
}
& ([scriptblock]::Create($accountRightsInitializer.Extent.Text + "`nInitialize-AccountRightsApi"))
if (-not ('RelayTestLabAccountRights' -as [type])) {
    throw 'The Windows account-rights interop helper did not compile in Windows PowerShell 5.1.'
}
$accountLookup = $installAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Get-LocalUserIfPresent'
}, $true)
$taskLookup = $installAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Get-ScheduledTaskIfPresent'
}, $true)
$lookupScript = [scriptblock]::Create(
    $accountLookup.Extent.Text + "`n" + $taskLookup.Extent.Text +
    "`nif (Get-LocalUserIfPresent -Name 'RelayTestLab-Test-Probe-NotFound') { throw 'Unexpected local account.' }" +
    "`nif (Get-ScheduledTaskIfPresent -Name 'RelayTestLab-Test-Probe-NotFound') { throw 'Unexpected task.' }")
& $lookupScript
$newLocalUser = Get-Command New-LocalUser -ErrorAction Stop
$registerTask = Get-Command Register-ScheduledTask -ErrorAction Stop
$setLocalUser = Get-Command Set-LocalUser -ErrorAction Stop
$setScheduledTask = Get-Command Set-ScheduledTask -ErrorAction Stop
foreach ($parameterName in @(
    @{ Command = $newLocalUser; Name = 'Name' },
    @{ Command = $newLocalUser; Name = 'Description' },
    @{ Command = $newLocalUser; Name = 'Password' },
    @{ Command = $newLocalUser; Name = 'UserMayNotChangePassword' },
    @{ Command = $registerTask; Name = 'User' },
    @{ Command = $registerTask; Name = 'Password' },
    @{ Command = $registerTask; Name = 'RunLevel' },
    @{ Command = $setLocalUser; Name = 'Name' },
    @{ Command = $setLocalUser; Name = 'Password' },
    @{ Command = $setScheduledTask; Name = 'TaskName' },
    @{ Command = $setScheduledTask; Name = 'Action' },
    @{ Command = $setScheduledTask; Name = 'User' },
    @{ Command = $setScheduledTask; Name = 'Password' }
)) {
    if (-not $parameterName.Command.Parameters.ContainsKey($parameterName.Name)) {
        throw "The current Windows PowerShell task cmdlet is missing '$($parameterName.Name)'."
    }
}
$passwordFunction = $installAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'New-SupervisorPassword'
}, $true)
$passwordGenerator = [scriptblock]::Create($passwordFunction.Extent.Text + "`nNew-SupervisorPassword")
foreach ($attempt in 1..3) {
    $generatedPassword = & $passwordGenerator
    if ($generatedPassword.Length -ne 64 -or
        $generatedPassword -notmatch '[A-Z]' -or
        $generatedPassword -notmatch '[a-z]' -or
        $generatedPassword -notmatch '\d' -or
        $generatedPassword -notmatch '[!@]') {
        throw 'Generated supervisor credentials do not satisfy the required random password format.'
    }
    $generatedPassword = $null
}
if ($installSource -match '(?i)Add-LocalGroupMember[^\r\n]*administratorsSid' -or
    $installSource -match '(?i)OperatorUser|OperatorSid' -or
    $installSource -match '(?i)-ExecutionPolicy\s+Bypass') {
    throw 'The installer must create a separate supervisor and must not alter the client account.'
}
$automationSource = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'TestLabAutomation.ps1') -Raw
if ($installSource -match '(?m)^\s*Start-ScheduledTask\b' -or
    $automationSource -notmatch 'Start-ScheduledTask -TaskName \$taskName' -or
    $automationSource -notmatch "'RelayTestLab-16\.4-Supervisor'") {
    throw 'Only the unprivileged client may start the exact protected supervisor task on demand.'
}
$existingTaskAccessStart = $installSource.IndexOf('if ($GrantExistingTaskRunAccess -or $RepairStagingAccess)')
$existingTaskAccessEnd = $installSource.IndexOf('$vms = @(Get-VM -Name', $existingTaskAccessStart)
if ($existingTaskAccessStart -lt 0 -or $existingTaskAccessEnd -le $existingTaskAccessStart) {
    throw     'The existing-task permission path could not be bounded for verification.'
}
$existingTaskAccessSource = $installSource.Substring(
    $existingTaskAccessStart, $existingTaskAccessEnd - $existingTaskAccessStart)
foreach ($forbiddenOperation in @(
    'Get-VM', 'Start-VM', 'Stop-VM', 'New-PSSession', 'New-LocalUser',
    'Register-ScheduledTask', 'Stop-ScheduledTask', 'Unregister-ScheduledTask',
    'Add-LocalGroupMember', 'Remove-LocalUser'
)) {
    if ($existingTaskAccessSource.Contains($forbiddenOperation)) {
        throw "The existing-task permission path unexpectedly performs '$forbiddenOperation'."
    }
}
if ($existingTaskAccessSource -notmatch 'Add-SupervisorBatchLogonRight -Sid \$account\.SID' -or
    $existingTaskAccessSource -notmatch 'New-ScheduledTaskAction -Execute \$expectedPowerShell' -or
    $existingTaskAccessSource -notmatch '-Argument \$expectedArguments -WorkingDirectory \$installRoot' -or
    $existingTaskAccessSource -notmatch 'Set-ScheduledTask -TaskName \$taskName -Action \$updatedAction' -or
    $existingTaskAccessSource -notmatch '-User \$supervisorAccount -Password \$supervisorPassword' -or
    $existingTaskAccessSource -notmatch 'Set-LocalUser -Name \$supervisorUserName -Password \$supervisorSecurePassword' -or
    $existingTaskAccessSource -notmatch 'Get-CimInstance -ClassName Win32_Service' -or
    $existingTaskAccessSource -notmatch "ExecutionPolicy RemoteSigned -File" -or
    $existingTaskAccessSource -notmatch '\$taskArgumentsMatchExpected -or \$taskArgumentsMatchLegacy' -or
    $existingTaskAccessSource -notmatch 'Update-ProtectedSupervisorStart' -or
    $existingTaskAccessSource -notmatch "LogonType -ne 'Password'" -or
    $existingTaskAccessSource -notmatch 'SupervisorWorkingDirectory = \$installRoot') {
    throw 'Existing-task repair must securely rotate the dedicated password and allow only the fixed RemoteSigned supervisor action.'
}
if ($bridgeSource -notmatch 'PipeAccessRights\]::ReadWrite' -or
    $bridgeSource -notmatch 'clientUserSecurityIdentifier') {
    throw 'The named-pipe ACL must grant the configured client SID access without granting it server creation rights.'
}
$startupEventIndex = $startSource.IndexOf("Write-SupervisorStartupEvent -Stage 'PROCESS_STARTED'")
$versionCheckIndex = $startSource.IndexOf('if ($PSVersionTable.PSVersion.Major -ne 5)')
if ($startupEventIndex -lt 0 -or $versionCheckIndex -lt 0 -or $startupEventIndex -gt $versionCheckIndex) {
    throw 'The supervisor must write its startup event before version and protected-file checks.'
}
if (-not $startSource.Contains('supervisor-startup.jsonl')) {
    throw 'The supervisor must continue logging from its first instruction.'
}
$startupWriter = $startAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Write-SupervisorStartupEvent'
}, $true)
$startupLogPath = Join-Path ([IO.Path]::GetTempPath()) ('RelayTestLab-startup-test-' + [Guid]::NewGuid().ToString('N') + '.jsonl')
$startupTest = [scriptblock]::Create(
    '$supervisorStartupLogPath = ' + "'" + $startupLogPath.Replace("'", "''") + "'" + "`n" +
    $startupWriter.Extent.Text + "`nWrite-SupervisorStartupEvent -Stage 'TEST_ENTRY'")
try {
    & $startupTest
    $startupRecord = Get-Content -LiteralPath $startupLogPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    if ($startupRecord.Stage -ne 'TEST_ENTRY' -or $startupRecord.ProcessId -ne $PID) {
        throw 'Supervisor startup logging did not persist its process entry.'
    }
}
finally {
    if (Test-Path -LiteralPath $startupLogPath -PathType Leaf) {
        Remove-Item -LiteralPath $startupLogPath -Force -ErrorAction Stop
    }
}

$protectedAclFunction = $startAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Assert-ProtectedScriptAcl'
}, $true)
$protectedAclTestRoot = Join-Path ([IO.Path]::GetTempPath()) (
    'RelayTestLab-protected-acl-' + [Guid]::NewGuid().ToString('N'))
$protectedAclTestPath = Join-Path $protectedAclTestRoot 'pinned.ps1'
$testSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
try {
    [IO.Directory]::CreateDirectory($protectedAclTestRoot) | Out-Null
    [IO.File]::WriteAllText($protectedAclTestPath, 'test', [Text.UTF8Encoding]::new($false))
    $readRights = [Security.AccessControl.FileSystemRights]::ReadAndExecute -bor
        [Security.AccessControl.FileSystemRights]::Synchronize
    $readFileRule = [Security.AccessControl.FileSystemAccessRule]::new(
        $testSid, $readRights, [Security.AccessControl.AccessControlType]::Allow)
    $readDirectoryRule = [Security.AccessControl.FileSystemAccessRule]::new(
        $testSid, $readRights, [Security.AccessControl.InheritanceFlags]::None,
        [Security.AccessControl.PropagationFlags]::None,
        [Security.AccessControl.AccessControlType]::Allow)
    $directoryAcl = [Security.AccessControl.DirectorySecurity]::new()
    $directoryAcl.SetAccessRuleProtection($true, $false)
    $directoryAcl.SetOwner($testSid)
    $null = $directoryAcl.AddAccessRule($readDirectoryRule)
    Set-Acl -LiteralPath $protectedAclTestRoot -AclObject $directoryAcl -ErrorAction Stop
    $fileAcl = [Security.AccessControl.FileSecurity]::new()
    $fileAcl.SetAccessRuleProtection($true, $false)
    $fileAcl.SetOwner($testSid)
    $null = $fileAcl.AddAccessRule($readFileRule)
    Set-Acl -LiteralPath $protectedAclTestPath -AclObject $fileAcl -ErrorAction Stop

    $readOnlyAclTest = [scriptblock]::Create(
        $protectedAclFunction.Extent.Text + "`nAssert-ProtectedScriptAcl -Path `$protectedAclTestPath")
    & $readOnlyAclTest

    & icacls.exe $protectedAclTestPath /grant ('*' + $testSid.Value + ':(WD)') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not add the test WriteData access rule.' }
    $writeAceRejected = $false
    try { & $readOnlyAclTest }
    catch {
        if ($_.Exception.Message -match 'A non-administrator can modify a protected Test Lab script') {
            $writeAceRejected = $true
        }
        else { throw }
    }
    if (-not $writeAceRejected) {
        throw 'Protected-script ACL verification did not reject an actual WriteData grant.'
    }
    Write-Output 'PASS: protected-script ACL verification accepts read/execute+sync and rejects actual write access.'
}
finally {
    if (Test-Path -LiteralPath $protectedAclTestPath -PathType Leaf) {
        $testSidArgument = '*' + $testSid.Value + ':(F)'
        & icacls.exe $protectedAclTestPath /grant $testSidArgument | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Could not restore the ACL test file permissions.' }
    }
    if (Test-Path -LiteralPath $protectedAclTestRoot -PathType Container) {
        $testSidArgument = '*' + $testSid.Value + ':(OI)(CI)(F)'
        & icacls.exe $protectedAclTestRoot /grant $testSidArgument | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Could not restore the ACL test directory permissions.' }
        Remove-Item -LiteralPath $protectedAclTestRoot -Recurse -Force -ErrorAction Stop
    }
}

$fileHashFunction = $installAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Get-FileSha256'
}, $true)
$protectedStartUpdateFunction = $installAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Update-ProtectedSupervisorStart'
}, $true)
$protectedUpdateRoot = Join-Path ([IO.Path]::GetTempPath()) (
    'RelayTestLab-start-update-' + [Guid]::NewGuid().ToString('N'))
$protectedUpdateEng = Join-Path $protectedUpdateRoot 'eng'
$updateSourcePath = Join-Path $protectedUpdateRoot 'source.ps1'
$updateProtectedPath = Join-Path $protectedUpdateEng 'TestLabBridgeStart.ps1'
$updateConfigPath = Join-Path $protectedUpdateRoot 'config.json'
try {
    [IO.Directory]::CreateDirectory($protectedUpdateEng) | Out-Null
    [IO.File]::WriteAllText($updateSourcePath, 'approved-new-start', [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllText($updateProtectedPath, 'approved-old-start', [Text.UTF8Encoding]::new($false))
    [IO.File]::SetAttributes($updateProtectedPath, [IO.FileAttributes]::ReadOnly)
    $oldStartHash = (Get-FileHash -LiteralPath $updateProtectedPath -Algorithm SHA256).Hash.ToUpperInvariant()
    $newStartHash = (Get-FileHash -LiteralPath $updateSourcePath -Algorithm SHA256).Hash.ToUpperInvariant()
    $updateConfig = [pscustomobject]@{
        FormatVersion = 1
        ExpectedHashes = [pscustomobject]@{ Start = $oldStartHash }
    }
    [IO.File]::WriteAllText($updateConfigPath, ($updateConfig | ConvertTo-Json -Depth 3),
        [Text.UTF8Encoding]::new($false))
    $updateCall = [scriptblock]::Create(
        $fileHashFunction.Extent.Text + "`n" +
        $protectedStartUpdateFunction.Extent.Text + "`n" +
        'Update-ProtectedSupervisorStart -SourcePath $updateSourcePath -ProtectedRoot $protectedUpdateRoot -Config $updateConfig -PreviousHash $oldStartHash -ExpectedHash $newStartHash')
    $updated = & $updateCall
    if (-not $updated -or
        (Get-FileHash -LiteralPath $updateProtectedPath -Algorithm SHA256).Hash.ToUpperInvariant() -cne $newStartHash -or
        (Get-Content -LiteralPath $updateConfigPath -Raw | ConvertFrom-Json).ExpectedHashes.Start -cne $newStartHash) {
        throw 'The verified supervisor start-script and configuration update did not persist.'
    }

    $updateConfig.ExpectedHashes.Start = $oldStartHash
    [IO.File]::WriteAllText($updateConfigPath, ($updateConfig | ConvertTo-Json -Depth 3),
        [Text.UTF8Encoding]::new($false))
    $recoveredPartialUpdate = & $updateCall
    if (-not $recoveredPartialUpdate -or
        (Get-Content -LiteralPath $updateConfigPath -Raw | ConvertFrom-Json).ExpectedHashes.Start -cne $newStartHash) {
        throw 'The supervisor update did not safely recover the old-config/new-script partial state.'
    }
    if (& $updateCall) {
        throw 'The supervisor start-script update was not idempotent after reaching the approved current state.'
    }
    $updateConfig.ExpectedHashes.Start = ('A' * 64)
    $unknownUpdateStateRejected = $false
    try { $null = & $updateCall }
    catch {
        if ($_.Exception.Message -match 'does not match an approved old, current, or retryable update state') {
            $unknownUpdateStateRejected = $true
        }
        else { throw }
    }
    if (-not $unknownUpdateStateRejected -or
        (Get-Content -LiteralPath $updateConfigPath -Raw | ConvertFrom-Json).ExpectedHashes.Start -cne $newStartHash -or
        (Get-FileHash -LiteralPath $updateProtectedPath -Algorithm SHA256).Hash.ToUpperInvariant() -cne $newStartHash) {
        throw 'The supervisor update did not reject an unknown hash state without modifying protected files.'
    }
    Write-Output 'PASS: pinned supervisor update is atomic per file, recovers partial state, and is idempotent.'
}
finally {
    if (Test-Path -LiteralPath $protectedUpdateRoot -PathType Container) {
        Remove-Item -LiteralPath $protectedUpdateRoot -Recurse -Force -ErrorAction Stop
    }
}

$taskDescriptorFunction = $installAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'New-TaskClientRunSecurityDescriptor'
}, $true)
$taskDescriptorCheckFunction = $installAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Test-TaskClientRunSecurityDescriptor'
}, $true)
& {
    Invoke-Expression $taskDescriptorFunction.Extent.Text
    Invoke-Expression $taskDescriptorCheckFunction.Extent.Text
    $clientSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $sddl = New-TaskClientRunSecurityDescriptor -ClientSid $clientSid
    if (-not (Test-TaskClientRunSecurityDescriptor -SecurityDescriptor $sddl -ClientSid $clientSid)) {
        throw 'Task ACL is not owned by Administrators with only SYSTEM/Admin full control and client read/run.'
    }
    $normalizedSddl = 'O:BAG:SYD:PAI(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200a9;;;' + $clientSid.Value + ')'
    if (-not (Test-TaskClientRunSecurityDescriptor -SecurityDescriptor $normalizedSddl -ClientSid $clientSid)) {
        throw 'Task ACL verification rejected Windows'' equivalent read/execute mask normalization.'
    }
    $unsafeDescriptors = New-Object 'System.Collections.Generic.List[string]'
    $unsafeDescriptors.Add('O:' + $clientSid.Value + 'G:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;' + $clientSid.Value + ')')
    $unsafeDescriptors.Add('O:SYG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;' + $clientSid.Value + ')')
    $unsafeDescriptors.Add('O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;' + $clientSid.Value + ')')
    $unsafeDescriptors.Add('O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;' + $clientSid.Value + ')(A;;FA;;;AU)')
    foreach ($unsafeDescriptor in $unsafeDescriptors) {
        if (Test-TaskClientRunSecurityDescriptor -SecurityDescriptor $unsafeDescriptor -ClientSid $clientSid) {
            throw 'The task ACL verifier accepted an unsafe owner or broader access grant.'
        }
    }
}

$invokeBridgeFunction = $automationAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Invoke-BridgeJson'
}, $true)
& {
    $mockClientPath = Join-Path ([IO.Path]::GetTempPath()) (
        'RelayTestLab-bridge-client-' + [Guid]::NewGuid().ToString('N') + '.ps1')
    $mockClient = @'
param([switch]$Status)
if (-not $Status) { throw 'Status switch was not bound.' }
[pscustomobject]@{ Success = $true; Operation = 'Status' } | ConvertTo-Json -Compress
'@
    try {
        [IO.File]::WriteAllText($mockClientPath, $mockClient, [Text.UTF8Encoding]::new($false))
        $bridgeClientPath = $mockClientPath
        Invoke-Expression $invokeBridgeFunction.Extent.Text
        $response = Invoke-BridgeJson -Parameters @{ Status = $true }
        if (-not $response.Success -or $response.Operation -ne 'Status') {
            throw 'Named Bridge-client parameters did not produce the expected response.'
        }
    }
    finally {
        if (Test-Path -LiteralPath $mockClientPath -PathType Leaf) {
            Remove-Item -LiteralPath $mockClientPath -Force -ErrorAction Stop
        }
    }
}

$waitForBridgeFunction = $automationAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Wait-ForBridge'
}, $true)
$communicationFailureFunction = $automationAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Test-CommunicationFailure'
}, $true)
& {
    Invoke-Expression $communicationFailureFunction.Extent.Text
    Invoke-Expression $waitForBridgeFunction.Extent.Text
    $script:bridgeStatusCalls = 0
    $script:supervisorTaskStarts = 0
    $script:mockBridgeStatus = [pscustomobject]@{
        Operation = 'Status'
        GuestName = [pscustomobject]@{ value = 'RELAY-TEST-LAB' }
        BaselineObservation = [pscustomobject]@{
            Result = 'PASS'
            Scope = 'CurrentIsolationAndDefenderOnly'
            CleanInstallationVerified = $false
            CheckpointRestored = $false
            VmConfiguration = [pscustomobject]@{ IsolationVerified = $true }
        }
    }
    function Invoke-BridgeJson {
        param([hashtable]$Parameters)
        if ($Parameters.Count -ne 1 -or -not $Parameters.Status) {
            throw 'The lifecycle client issued a non-status request while checking readiness.'
        }
        $script:bridgeStatusCalls++
        if ($script:bridgeStatusCalls -eq 1) { throw [IO.IOException]::new('test pipe unavailable') }
        $script:mockBridgeStatus
    }
    function Start-ScheduledTask {
        param([string]$TaskName, [string]$ErrorAction)
        if ($TaskName -ne 'RelayTestLab-16.4-Supervisor') {
            throw 'The client attempted to start a non-Relay task.'
        }
        $script:supervisorTaskStarts++
    }
    function Start-Sleep {}
    $status = Wait-ForBridge
    if ($status.Operation -ne 'Status' -or $script:bridgeStatusCalls -ne 2 -or
        $script:supervisorTaskStarts -ne 1) {
        throw 'The client did not start the protected task and recheck Bridge status.'
    }
    foreach ($case in @('wrong-guest', 'failed-isolation', 'failed-baseline')) {
        switch ($case) {
            'wrong-guest' { $script:mockBridgeStatus.GuestName.value = 'OTHER-GUEST' }
            'failed-isolation' { $script:mockBridgeStatus.BaselineObservation.VmConfiguration.IsolationVerified = $false }
            'failed-baseline' { $script:mockBridgeStatus.BaselineObservation.Result = 'FAIL' }
        }
        $gateRejected = $false
        try { $null = Wait-ForBridge }
        catch {
            if ($_.Exception.Message -match 'Bridge status did not verify the configured guest') {
                $gateRejected = $true
            }
            else { throw }
        }
        if (-not $gateRejected -or $script:supervisorTaskStarts -ne 1) {
            throw "Bridge readiness did not fail closed for '$case'."
        }
        $script:mockBridgeStatus.GuestName.value = 'RELAY-TEST-LAB'
        $script:mockBridgeStatus.BaselineObservation.VmConfiguration.IsolationVerified = $true
        $script:mockBridgeStatus.BaselineObservation.Result = 'PASS'
    }
    $script:mockBridgeStatus.GuestName = 'RELAY-TEST-LAB'
    if ((Wait-ForBridge).Operation -ne 'Status') {
        throw 'Bridge readiness rejected the legacy string guest-name response.'
    }
    Remove-Variable -Name bridgeStatusCalls, supervisorTaskStarts, mockBridgeStatus -Scope Script
}

$pinFiles = @{
    Manager = 'TestLabBridgeManager.ps1'
    Bridge = 'TestLabBridge.ps1'
    TestLab = 'TestLab.ps1'
    Start = 'TestLabBridgeStart.ps1'
    Isolation = 'TestLabVmIsolation.ps1'
}
foreach ($name in $pinFiles.Keys) {
    $match = [regex]::Match($installSource, "(?m)^\s+$name\s*=\s*'([0-9A-F]{64})'")
    if (-not $match.Success) { throw "Installer SHA-256 pin '$name' is missing or incomplete." }
    $sourcePath = Join-Path $PSScriptRoot $pinFiles[$name]
    $actualHash = (Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($match.Groups[1].Value -cne $actualHash) {
        throw "Installer SHA-256 pin '$name' does not match '$($pinFiles[$name])'."
    }
}
if ($bridgeSource -match '(?i)Restore-VMSnapshot|-TurnOff') {
    throw 'The bridge contains a checkpoint restore or abrupt power-off operation without a trusted verifier.'
}
Write-Output 'PASS: installer creates a restricted startup supervisor and never elevates the client or runs arbitrary host commands.'
Write-Output 'PASS: local-account description and collision checks fit Windows limits and prevent duplicate installation resources.'
Write-Output 'PASS: generated supervisor password satisfies length and complexity requirements.'
Write-Output 'PASS: task permission is restricted to read/run and the client starts only the fixed supervisor.'

& {
    $isolationSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'TestLabVmIsolation.ps1'))
    $isolationScript = [scriptblock]::Create($isolationSource)
    $script:targetVm = [pscustomobject]@{
        Id = [Guid]::NewGuid(); Name = 'RELAY TEST LAB'; Generation = 2
    }
    $script:otherVm = [pscustomobject]@{
        Id = [Guid]::NewGuid(); Name = 'Unrelated VM'; Generation = 2
    }
    $script:otherDiskPath = 'C:\VM\other.vhdx'
    $script:connected = $false
    $script:attachedIso = $false
    function Get-VM {
        param($Id)
        if ($PSBoundParameters.ContainsKey('Id')) { return $script:targetVm }
        return @($script:targetVm, $script:otherVm)
    }
    function Get-VMNetworkAdapter {
        param($VM)
        if ($script:connected) { [pscustomobject]@{ SwitchName = 'external' } }
        else { [pscustomobject]@{ SwitchName = $null } }
    }
    function Get-VMHardDiskDrive {
        param($VM)
        if ($VM.Id -eq $script:targetVm.Id) {
            [pscustomobject]@{ Path = 'C:\VM\guest.vhdx' }
        }
        else {
            [pscustomobject]@{ Path = $script:otherDiskPath }
        }
    }
    function Get-DiskImage { param($ImagePath) [pscustomobject]@{ Attached = $false } }
    function Get-VHD { param($Path) [pscustomobject]@{ ParentPath = $null } }
    function Get-VMDvdDrive {
        if ($script:attachedIso) { [pscustomobject]@{ Path = 'C:\host.iso' } }
    }
    $accepted = & $isolationScript -VmId $script:targetVm.Id
    if ($accepted.Id -ne $script:targetVm.Id) { throw 'Isolation verifier returned the wrong VM.' }
    foreach ($case in @(
        @{ Name = 'connected adapter'; Action = { $script:connected = $true } },
        @{ Name = 'shared disk'; Action = { $script:connected = $false; $script:otherDiskPath = 'C:\VM\guest.vhdx' } },
        @{ Name = 'host-backed ISO'; Action = { $script:otherDiskPath = 'C:\VM\other.vhdx'; $script:attachedIso = $true } }
    )) {
        & $case.Action
        $rejected = $false
        try { & $isolationScript -VmId $script:targetVm.Id | Out-Null }
        catch { $rejected = $true }
        if (-not $rejected) { throw "Isolation verifier accepted a $($case.Name)." }
    }
    Remove-Variable -Name targetVm, otherVm, otherDiskPath, connected, attachedIso -Scope Script
}
Write-Output 'PASS: VM startup preflight rejects connected networks, shared disks and host-backed ISO media.'
$managerFunctions = @{}
foreach ($function in $managerAst.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst]
}, $true)) {
    $managerFunctions[$function.Name] = $function
}
function Assert-ApprovedTestLabSource {}

& {
    $startFunctions = @{}
    foreach ($function in $startAst.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst]
    }, $true)) {
        $startFunctions[$function.Name] = $function
    }
    $installFunctions = @{}
    foreach ($function in $installAst.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst]
    }, $true)) {
        $installFunctions[$function.Name] = $function
    }
    Invoke-Expression $startFunctions['Assert-SafeFile'].Extent.Text
    Invoke-Expression $startFunctions['Read-ProtectedCredential'].Extent.Text
    Invoke-Expression $installFunctions['Protect-GuestCredential'].Extent.Text
    $directory = Join-Path ([IO.Path]::GetTempPath()) ('RelayTestLab-credential-' + [Guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $directory -ErrorAction Stop
    $credentials = @(
        [pscustomobject]@{ Role = 'Session'; UserName = 'RELAY-TEST-LAB\Control'; Password = 'Control-Only-Secret' },
        [pscustomobject]@{ Role = 'Runner'; UserName = 'RELAY-TEST-LAB\RelayTestRunner'; Password = 'Runner-Only-Secret' }
    )
    try {
        foreach ($entry in $credentials) {
            $secure = ConvertTo-SecureString $entry.Password -AsPlainText -Force
            $credential = [System.Management.Automation.PSCredential]::new($entry.UserName, $secure)
            $path = Join-Path $directory ($entry.Role + '.bin')
            Protect-GuestCredential -Credential $credential -Path $path -Role $entry.Role
            $restored = Read-ProtectedCredential -Path $path -Role $entry.Role
            if ($restored.UserName -ne $entry.UserName -or
                $restored.GetNetworkCredential().Password -cne $entry.Password) {
                throw "DPAPI credential round trip failed for role '$($entry.Role)'."
            }
            $secure.Dispose()
            $restored.Password.Dispose()
        }
        $crossRoleRejected = $false
        try { Read-ProtectedCredential -Path (Join-Path $directory 'Session.bin') -Role Runner | Out-Null }
        catch [System.Security.Cryptography.CryptographicException] { $crossRoleRejected = $true }
        if (-not $crossRoleRejected) { throw 'Credential ciphertext was accepted for the wrong session role.' }
    }
    finally {
        Remove-Item -LiteralPath $directory -Recurse -Force -ErrorAction Stop
    }
}
Write-Output 'PASS: control and runner credentials round-trip under role-bound DPAPI protection.'
& {
    Invoke-Expression $managerFunctions['Get-ApprovedBridgeBytes'].Extent.Text
    $path = Join-Path ([IO.Path]::GetTempPath()) ('RelayBridgeApproval-' + [Guid]::NewGuid().ToString('N'))
    try {
        [IO.File]::WriteAllText($path, 'approved')
        $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
        $bytes = Get-ApprovedBridgeBytes -Path $path -ExpectedHash $hash
        [IO.File]::WriteAllText($path, 'changed')
        if ([Text.Encoding]::UTF8.GetString($bytes) -ne 'approved') {
            throw 'The verified snapshot changed after the file was modified.'
        }
        $rejected = $false
        try { Get-ApprovedBridgeBytes -Path $path -ExpectedHash $hash | Out-Null }
        catch {
            if ($_.Exception.Message -notmatch 'Bridge SHA-256 mismatch') { throw }
            $rejected = $true
        }
        if (-not $rejected) { throw 'Changed bridge bytes were accepted.' }
    }
    finally { Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue }
}
Write-Output 'PASS: manager runs pinned bridge bytes and rejects changed privileged code.'

& {
    Invoke-Expression $managerFunctions['Invoke-SupervisedBridge'].Extent.Text
    function Write-ManagerEvent {}
    function Start-Sleep {}
    $script:managerTestCalls = 0
    $session = [pscustomobject]@{ State = 'Opened' }
    $bridge = { $script:managerTestCalls++; throw [InvalidOperationException]::new('test failure') }
    $rejected = $false
    try { Invoke-SupervisedBridge -Bridge $bridge -Arguments @{} -Session $session -RunnerSession $session -MaximumFailures 2 }
    catch {
        if ($_.Exception.Message -notmatch 'failed 2 times') { throw }
        $rejected = $true
    }
    if (-not $rejected -or $script:managerTestCalls -ne 2) { throw 'Manager retry limit failed.' }
    $script:managerTestCalls = 0
    $bridge = { $script:managerTestCalls++; throw [UnauthorizedAccessException]::new('test denial') }
    $rejected = $false
    try { Invoke-SupervisedBridge -Bridge $bridge -Arguments @{} -Session $session -RunnerSession $session }
    catch {
        if ($_.Exception.Message -notmatch 'access was denied') { throw }
        $rejected = $true
    }
    if (-not $rejected -or $script:managerTestCalls -ne 1) { throw 'Access denial must not restart or stop another process.' }
    $script:managerTestCalls = 0
    $session.State = 'Closed'
    $rejected = $false
    try { Invoke-SupervisedBridge -Bridge $bridge -Arguments @{} -Session $session -RunnerSession $session }
    catch {
        if ($_.Exception.Message -notmatch 'session is no longer open') { throw }
        $rejected = $true
    }
    if (-not $rejected -or $script:managerTestCalls -ne 0) { throw 'Closed sessions must stop recovery.' }
    Remove-Variable -Name managerTestCalls -Scope Script
}
Write-Output 'PASS: manager bounds restarts and stops on denial or a closed session.'

& {
    Invoke-Expression $managerFunctions['Test-ManagerAuthenticationFailure'].Extent.Text
    Invoke-Expression $managerFunctions['Connect-TestLabSessions'].Extent.Text
    function Write-ManagerEvent {}
    function Start-Sleep {}
    $script:connectionAttempts = 0
    $script:connected = $false
    $script:alwaysFail = $false
    $script:authenticationLockoutPath = Join-Path ([IO.Path]::GetTempPath()) (
        'RelayTestLab-auth-lockout-' + [Guid]::NewGuid().ToString('N'))
    $vmId = [Guid]::NewGuid()
    function Get-VM { param($Id) [pscustomobject]@{ Id = $Id; Name = 'RELAY TEST LAB'; State = 'Running' } }
    function Get-VMNetworkAdapter {
        if ($script:connected) { [pscustomobject]@{ SwitchName = 'external' } }
    }
    $isolationVerifier = {
        param($VmId)
        if ($script:connected) { throw [Security.SecurityException]::new('connected network') }
        Get-VM -Id $VmId
    }
    function New-PSSession {
        $script:connectionAttempts++
        if ($script:alwaysFail) { throw [UnauthorizedAccessException]::new('test credential rejected') }
        if ($script:connectionAttempts -eq 1) { throw 'Guest not ready' }
        [pscustomobject]@{ State = 'Opened' }
    }
    $secret = ConvertTo-SecureString 'test-only' -AsPlainText -Force
    $credential = [System.Management.Automation.PSCredential]::new('test', $secret)
    $result = Connect-TestLabSessions -VmId $vmId -Credential $credential `
        -RunnerCredential $credential -IsolationVerifier $isolationVerifier
    if ($script:connectionAttempts -ne 3 -or $result.Session.State -ne 'Opened' -or
        $result.RunnerSession.State -ne 'Opened') { throw 'Failed to recover both sessions after a transient error.' }
    $script:connected = $true
    try {
        Connect-TestLabSessions -VmId $vmId -Credential $credential `
            -RunnerCredential $credential -IsolationVerifier $isolationVerifier
        throw 'A connected adapter was accepted.'
    }
    catch {
        if ($_.Exception -isnot [Security.SecurityException]) { throw }
    }
    if ($script:connectionAttempts -ne 3) { throw 'Credentials were sent to a connected VM.' }
    $script:connected = $false
    $script:alwaysFail = $true
    $script:connectionAttempts = 0
    try {
        Connect-TestLabSessions -VmId $vmId -Credential $credential `
            -RunnerCredential $credential -IsolationVerifier $isolationVerifier
        throw 'Repeated authentication failures were accepted.'
    }
    catch {
        if ($_.Exception.Message -notmatch 'failed three times') { throw }
    }
    if ($script:connectionAttempts -ne 3) { throw 'Authentication retries were not bounded.' }
    if (-not (Test-Path -LiteralPath $script:authenticationLockoutPath -PathType Leaf)) {
        throw 'Repeated authentication failures did not persist the retry lockout.'
    }
    Remove-Item -LiteralPath $script:authenticationLockoutPath -Force -ErrorAction Stop
    Remove-Variable -Name connectionAttempts, connected, alwaysFail, authenticationLockoutPath -Scope Script
}
Write-Output 'PASS: reconnection retries readiness, bounds authentication and refuses connected networks.'

& {
    Invoke-Expression $managerFunctions['Test-ManagerAuthenticationFailure'].Extent.Text
    Invoke-Expression $managerFunctions['Connect-TestLabSessions'].Extent.Text
    function Write-ManagerEvent {}
    function Start-Sleep {}
    $script:vmState = 'Off'
    $script:startVmCalls = 0
    $script:connectCalls = 0
    $vmId = [Guid]::NewGuid()
    function Get-VM {
        param($Id)
        [pscustomobject]@{ Id = $Id; Name = 'RELAY TEST LAB'; State = $script:vmState }
    }
    function Get-VMNetworkAdapter { [pscustomobject]@{ SwitchName = $null } }
    $isolationVerifier = { param($VmId) Get-VM -Id $VmId }
    function Start-VM {
        param($VM)
        $script:startVmCalls++
        $script:vmState = 'Running'
    }
    function New-PSSession {
        $script:connectCalls++
        [pscustomobject]@{ State = 'Opened' }
    }
    $secret = ConvertTo-SecureString 'test-only' -AsPlainText -Force
    $credential = [System.Management.Automation.PSCredential]::new('test', $secret)
    $result = Connect-TestLabSessions -VmId $vmId -Credential $credential `
        -RunnerCredential $credential -IsolationVerifier $isolationVerifier
    if ($script:startVmCalls -ne 1 -or $script:vmState -ne 'Running' -or
        $script:connectCalls -ne 2 -or $result.Session.State -ne 'Opened' -or
        $result.RunnerSession.State -ne 'Opened') {
        throw 'Supervisor did not start the exact pinned stopped VM before creating PowerShell Direct sessions.'
    }
    Remove-Variable -Name vmState, startVmCalls, connectCalls -Scope Script
}
Write-Output 'PASS: supervisor starts an isolated pinned VM before reconnecting PowerShell Direct.'

& {
    Invoke-Expression $managerFunctions['Invoke-SupervisedBridge'].Extent.Text
    function Write-ManagerEvent {}
    function Start-Sleep {}
    function Remove-PSSession {}
    function Connect-TestLabSessions {
        param($VmId, $Credential, $RunnerCredential, $IsolationVerifier)
        [pscustomobject]@{
            Session = [pscustomobject]@{ State = 'Opened' }
            RunnerSession = [pscustomobject]@{ State = 'Opened' }
        }
    }
    $script:managerTestCalls = 0
    $secret = ConvertTo-SecureString 'test-only' -AsPlainText -Force
    $credential = [System.Management.Automation.PSCredential]::new('test', $secret)
    $session = [pscustomobject]@{ State = 'Opened' }
    $parameters = @{
        Session = $session; RunnerSession = $session
        ConfirmCleanCheckpointApplied = $true; UseCurrentTestBaseline = $false
    }
    $bridge = {
        param($Session, $RunnerSession, $ConfirmCleanCheckpointApplied, $UseCurrentTestBaseline)
        $script:managerTestCalls++
        if ($script:managerTestCalls -eq 1) {
            throw [InvalidOperationException]::new('RelayTestLabSessionUnavailable: simulated disconnect',
                [UnauthorizedAccessException]::new('guest session lost'))
        }
        if ($ConfirmCleanCheckpointApplied -or -not $UseCurrentTestBaseline -or
            $Session.State -ne 'Opened' -or $RunnerSession.State -ne 'Opened') {
            throw 'Reconnection retained unverified baseline or failed to replace sessions.'
        }
        throw 'finished simulation'
    }
    try {
        Invoke-SupervisedBridge -Bridge $bridge -Arguments $parameters -Session $session -RunnerSession $session `
            -VmId ([Guid]::NewGuid()) -ReconnectCredential $credential -ReconnectRunnerCredential $credential -MaximumFailures 1
        throw 'Supervisor unexpectedly returned.'
    }
    catch {
        if ($_.Exception.Message -notmatch 'failed 1 times') { throw }
    }
    if ($script:managerTestCalls -ne 2 -or $parameters.ConfirmCleanCheckpointApplied -or
        -not $parameters.UseCurrentTestBaseline) { throw 'Disconnected session did not recover safely.' }
    Remove-Variable -Name managerTestCalls -Scope Script
}
Write-Output 'PASS: supervisor reconnects after a heartbeat failure and invalidates baseline confirmation.'

$heartbeatFunction = @($bridgeAst.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Assert-BridgeSessionsAlive'
}, $true))[0]
& {
    Invoke-Expression $heartbeatFunction.Extent.Text
    $Session = [pscustomobject]@{ State = 'Opened'; InstanceId = [Guid]::NewGuid() }
    $RunnerSession = [pscustomobject]@{ State = 'Opened'; InstanceId = [Guid]::NewGuid() }
    $script:heartbeatCalls = 0
    function Invoke-Command {
        $script:heartbeatCalls++
        if ($script:heartbeatCalls -eq 2) { throw 'Runner disconnected' }
    }
    try {
        Assert-BridgeSessionsAlive
        throw 'A broken runner connection was accepted.'
    }
    catch {
        if ($_.Exception.Message -notmatch 'RelayTestLabSessionUnavailable') { throw }
    }
    if ($script:heartbeatCalls -ne 2) { throw 'Both distinct sessions were not checked.' }
    Remove-Variable -Name heartbeatCalls -Scope Script
}
Write-Output 'PASS: heartbeat detects loss of either PowerShell Direct session.'

$requestReaderFunction = @($bridgeAst.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Read-BridgeRequestLine'
}, $true))[0]
& {
    Invoke-Expression $requestReaderFunction.Extent.Text
    foreach ($case in @(
        @{ Text = "{`"Operation`":`"Status`"}`r`n"; Expected = '{"Operation":"Status"}' },
        @{ Text = ([string][char]0xFEFF + "{`"Operation`":`"Status`"}`r`n"); Expected = '{"Operation":"Status"}' },
        @{ Text = (('a' * 16385) + "`n"); Error = 'exceeds' },
        @{ Text = 'partial'; Error = 'newline' }
    )) {
        $stream = [IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($case.Text))
        try {
            if ($case.ContainsKey('Expected')) {
                if ((Read-BridgeRequestLine -Stream $stream) -ne $case.Expected) { throw 'Valid request changed.' }
            }
            else {
                $rejected = $false
                try { Read-BridgeRequestLine -Stream $stream | Out-Null }
                catch {
                    if ($_.Exception.Message -notmatch $case.Error) { throw }
                    $rejected = $true
                }
                if (-not $rejected) { throw 'Invalid request was accepted.' }
            }
        }
        finally { $stream.Dispose() }
    }
    $name = 'RelayRequestTest-' + [Guid]::NewGuid().ToString('N')
    $server = [IO.Pipes.NamedPipeServerStream]::new($name, [IO.Pipes.PipeDirection]::InOut, 1,
        [IO.Pipes.PipeTransmissionMode]::Byte, [IO.Pipes.PipeOptions]::Asynchronous)
    $client = [IO.Pipes.NamedPipeClientStream]::new('.', $name, [IO.Pipes.PipeDirection]::InOut,
        [IO.Pipes.PipeOptions]::Asynchronous)
    try {
        $pending = $server.BeginWaitForConnection($null, $null)
        $client.Connect(2000)
        $server.EndWaitForConnection($pending)
        $rejected = $false
        try { Read-BridgeRequestLine -Stream $server -TimeoutMilliseconds 100 | Out-Null }
        catch {
            if ($_.Exception.Message -notmatch 'timed out') { throw }
            $rejected = $true
        }
        if (-not $rejected) { throw 'Stalled request did not time out.' }
    }
    finally {
        $server.Dispose()
        $client.Dispose()
    }
}
Write-Output 'PASS: bridge rejects oversized, incomplete and stalled pipe requests.'

$hashFunction = @($bridgeAst.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Assert-TestLabSourceHash'
}, $true))[0]
& {
    Invoke-Expression $hashFunction.Extent.Text
    $bytes = [Text.Encoding]::UTF8.GetBytes('relay-test')
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try { $knownHash = [BitConverter]::ToString($sha256.ComputeHash($bytes)).Replace('-', '') }
    finally { $sha256.Dispose() }
    if ((Assert-TestLabSourceHash -Bytes $bytes -ExpectedHash $knownHash) -ne $knownHash) {
        throw 'Matching source hash was not accepted.'
    }
    $rejected = $false
    try { Assert-TestLabSourceHash -Bytes $bytes -ExpectedHash ('0' * 64) }
    catch {
        if ($_.Exception.Message -notmatch 'independently supplied approved SHA-256') { throw }
        $rejected = $true
    }
    if (-not $rejected) { throw 'A mismatched source hash was not rejected.' }
}
Write-Output 'PASS: elevated script bytes require the approved SHA-256.'

$functions = @{}
foreach ($function in $labAst.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst]
}, $true)) {
    $functions[$function.Name] = $function
}

foreach ($case in @(
    @{ Name = 'Invoke-TestAssetStage'; Expected = @('Session'); Forbidden = @('RunnerSession', 'GuestRunnerIdentity') },
    @{ Name = 'Invoke-TestLabOfflineSuite'; Expected = @('Session', 'RunnerSession', 'GuestRunnerIdentity'); Forbidden = @() }
)) {
    $definition = $functions[$case.Name]
    if (-not $definition) { throw "Missing function '$($case.Name)'." }
    $names = @($definition.Body.ParamBlock.Parameters | ForEach-Object { $_.Name.VariablePath.UserPath })
    foreach ($name in $case.Expected) {
        if ($name -notin $names) { throw "$($case.Name) lacks parameter '$name'." }
    }
    foreach ($name in $case.Forbidden) {
        if ($name -in $names) { throw "$($case.Name) unexpectedly accepts parameter '$name'." }
    }
}

foreach ($case in @(
    @{ Name = 'Invoke-TestAssetStage'; Expected = @('Session'); Forbidden = @('RunnerSession', 'GuestRunnerIdentity') },
    @{ Name = 'Invoke-TestLabOfflineSuite'; Expected = @('Session', 'RunnerSession', 'GuestRunnerIdentity'); Forbidden = @() }
)) {
    $calls = @($labAst.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and
            $node.GetCommandName() -eq $case.Name
    }, $true))
    if ($calls.Count -ne 1) { throw "Expected one call to '$($case.Name)'." }
    $names = @($calls[0].CommandElements | Where-Object {
        $_ -is [System.Management.Automation.Language.CommandParameterAst]
    } | ForEach-Object { $_.ParameterName })
    foreach ($name in $case.Expected) {
        if ($name -notin $names) { throw "$($case.Name) call lacks '$name'." }
    }
    foreach ($name in $case.Forbidden) {
        if ($name -in $names) { throw "$($case.Name) call unexpectedly passes '$name'." }
    }
}
Write-Output 'PASS: stage and runner session parameters are correctly bound.'

& {
    $definition = $functions['Assert-HyperVIsolation'].Extent.Text
    Invoke-Expression $definition
    function Get-VM { [pscustomobject]@{ Name = 'RELAY TEST LAB'; State = 'Running'; Generation = 2 } }
    function Get-VMNetworkAdapter { [pscustomobject]@{ SwitchName = 'UnapprovedSwitch' } }
    $rejected = $false
    try {
        Assert-HyperVIsolation -Name 'RELAY TEST LAB' -NoHostRedirectionConfirmed $true -DisposableDisksConfirmed $true
    }
    catch {
        if ($_.Exception.Message -notmatch 'connected network adapter') { throw }
        $rejected = $true
    }
    if (-not $rejected) { throw 'A connected adapter was not rejected.' }
}
Write-Output 'PASS: a connected guest adapter is rejected before test operations.'

$bridgeFunction = @($bridgeAst.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Invoke-BridgeRequest'
}, $true))[0]
& {
    Invoke-Expression $bridgeFunction.Extent.Text
    function Resolve-ApprovedPath { 'approved' }
    function Get-FileHash { [pscustomobject]@{ Hash = 'expected' } }
    $testLabScript = { throw 'simulated staging failure' }
    $testLabHash = 'expected'
    $testLabInputsRoot = 'unused'
    $repositoryRoot = 'unused'
    $Session = $null
    $UseCurrentTestBaseline = $true
    $response = Invoke-BridgeRequest -Request ([pscustomobject]@{
        Operation = 'StageAssets'
        TestAssetSet = 'SHIELD'
    })
    if ($response.Success -or $response.Operation -ne 'StageAssets' -or
        $response.Error -notmatch 'simulated staging failure') {
        throw 'Staging failures were not surfaced correctly.'
    }
}
Write-Output 'PASS: staging failures preserve the real diagnostic.'

& {
    Invoke-Expression $bridgeFunction.Extent.Text
    function Invoke-RelayLifecycle {
        param($RunId, $Action)
        [pscustomobject]@{ RunId = $RunId; State = 'RUNNING'; UiVerified = $true }
    }
    $runId = 'Relay1640-20261213-153000-abcd1234'
    $result = Invoke-BridgeRequest -Request ([pscustomobject]@{
        Operation = 'LaunchRelay'; Action = 'Start'; RunId = $runId
    })
    if (-not $result.Success -or $result.Status.RunId -ne $runId -or
        $result.Action -ne 'Start' -or -not $result.Status.UiVerified) {
        throw 'LaunchRelay did not dispatch the restricted request correctly.'
    }
    foreach ($request in @(
        [pscustomobject]@{ Operation = 'LaunchRelay'; Action = 'Execute'; RunId = $runId },
        [pscustomobject]@{ Operation = 'LaunchRelay'; Action = 'Start'; RunId = '..\other' },
        [pscustomobject]@{ Operation = 'LaunchRelay'; Action = 'Start'; RunId = $runId; Command = 'unexpected' }
    )) {
        $rejected = $false
        try { Invoke-BridgeRequest -Request $request | Out-Null }
        catch {
            if ($_.Exception.Message -notmatch 'valid Action and RunId') { throw }
            $rejected = $true
        }
        if (-not $rejected) { throw 'An unsafe LaunchRelay request was accepted.' }
    }
}
Write-Output 'PASS: LaunchRelay accepts only its bounded actions and run identifier.'

& {
    $vmFunction = @($bridgeAst.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Invoke-BridgeVmLifecycle'
    }, $true))[0]
    $pinnedVmFunction = @($bridgeAst.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Get-BridgePinnedVm'
    }, $true))[0]
    $manifestFunction = @($bridgeAst.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Assert-CheckpointRestoreUnavailable'
    }, $true))[0]
    Invoke-Expression $pinnedVmFunction.Extent.Text
    Invoke-Expression $manifestFunction.Extent.Text
    Invoke-Expression $vmFunction.Extent.Text
    $PinnedVmId = [Guid]::NewGuid()
    $script:restoreCalls = 0
    function Get-VM { param($Id) [pscustomobject]@{ Id = $Id; Name = 'RELAY TEST LAB'; State = 'Off' } }
    function Get-VMNetworkAdapter { [pscustomobject]@{ SwitchName = $null } }
    function Get-VMHardDiskDrive { [pscustomobject]@{ Path = 'C:\VM\guest.vhdx' } }
    function Get-VMDvdDrive {}
    function Restore-VMSnapshot { $script:restoreCalls++ }
    function Start-VM { $script:restoreCalls++ }
    $rejected = $false
    try { Invoke-BridgeVmLifecycle -Action RestoreVerifiedCheckpoint }
    catch {
        if ($_.Exception.Message -notmatch 'No trusted checkpoint verifier') { throw }
        $rejected = $true
    }
    if (-not $rejected -or $script:restoreCalls -ne 0) {
        throw 'Checkpoint restore proceeded without a verified manifest.'
    }
    Remove-Variable -Name restoreCalls -Scope Script
}
Write-Output 'PASS: checkpoint restore fails closed without trusted verification evidence.'

& {
    $definition = @($bridgeAst.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Invoke-RelayLifecycle'
    }, $true))[0]
    Invoke-Expression $definition.Extent.Text
    function Assert-ApprovedOfflineSuiteRun {
        [pscustomobject]@{ Report = [pscustomobject]@{ Result = 'PASS'; RunnerManifestSHA256 = ('A' * 64) } }
    }
    function Invoke-Command { throw 'Guest command must not run on an unverified baseline.' }
    $RunnerSession = [pscustomobject]@{ State = 'Opened' }
    $runnerIdentity = [pscustomobject]@{ Sid = 'S-1-5-21-1' }
    $UseCurrentTestBaseline = $true
    $ConfirmCleanCheckpointApplied = $false
    foreach ($action in @('Start', 'Restart')) {
        $rejected = $false
        try { Invoke-RelayLifecycle -RunId 'Relay1640-20261213-153000-abcd1234' -Action $action | Out-Null }
        catch {
            if ($_.Exception.Message -notmatch 'operator-confirmed clean baseline') { throw }
            $rejected = $true
        }
        if (-not $rejected) { throw "$action accepted an unverified baseline." }
    }
    $worker = @($definition.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.StringConstantExpressionAst] -and
            $node.Value.Contains('__RUN_ID__') -and $node.Value.Contains('Write-RelayStatus')
    }, $true))
    if ($worker.Count -ne 1) { throw 'Expected one fixed guest UI worker.' }
    $tokens = $null
    $errors = $null
    $null = [System.Management.Automation.Language.Parser]::ParseInput($worker[0].Value, [ref]$tokens, [ref]$errors)
    if ($errors.Count -ne 0) { throw "Guest UI worker has a syntax error: $($errors[0].Message)" }
}
Write-Output 'PASS: LaunchRelay blocks an unverified baseline and its fixed guest worker parses.'

& {
    $definition = @($bridgeAst.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Assert-ApprovedOfflineSuiteRun'
    }, $true))[0]
    Invoke-Expression $definition.Extent.Text
    $path = Join-Path ([IO.Path]::GetTempPath()) ('RelayOversizedReport-' + [Guid]::NewGuid().ToString('N'))
    try {
        $stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $stream.SetLength(4MB + 1) }
        finally { $stream.Dispose() }
        $script:oversizedReport = $path
        $testLabArtifactsRoot = 'unused'
        function Resolve-ApprovedPath { return $script:oversizedReport }
        $rejected = $false
        try { Assert-ApprovedOfflineSuiteRun -RunId 'Relay1640-20261213-153000-abcd1234' | Out-Null }
        catch {
            if ($_.Exception.Message -notmatch 'exceeds the 4 MiB') { throw }
            $rejected = $true
        }
        if (-not $rejected) { throw 'Oversized host report was not rejected.' }
    }
    finally {
        Remove-Item -LiteralPath $path -Force -ErrorAction Stop
        Remove-Variable -Name oversizedReport -Scope Script
    }
}
Write-Output 'PASS: elevated lifecycle report reads are bounded.'

& {
    $definition = @($bridgeAst.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Invoke-RelayLifecycle'
    }, $true))[0]
    $worker = @($definition.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.StringConstantExpressionAst] -and
            $node.Value.Contains('__RUN_ID__') -and $node.Value.Contains('Write-RelayStatus')
    }, $true))[0].Value
    $root = Join-Path ([IO.Path]::GetTempPath()) ('RelayLifecycleTest-' + [Guid]::NewGuid().ToString('N'))
    $payload = Join-Path $root 'payload'
    $control = Join-Path $root 'control'
    $null = New-Item -ItemType Directory -Path $payload, $control, (Join-Path $control 'data')
    try {
        $exe = Join-Path $payload 'Relay.App.exe'
        [IO.File]::WriteAllText($exe, 'synthetic fixture; never executed')
        $entry = [pscustomobject]@{
            Path = 'Relay.App.exe'
            Length = (Get-Item -LiteralPath $exe).Length
            SHA256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
        }
        $manifestPath = Join-Path $payload '_scenario-runner-manifest.json'
        [IO.File]::WriteAllText($manifestPath, ([pscustomobject]@{ Files = @($entry) } | ConvertTo-Json -Compress))
        $manifestHash = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash
        [IO.File]::WriteAllText((Join-Path $control 'data\relay.db'), 'fixture')
        [IO.File]::WriteAllText((Join-Path $control 'close.request'), 'close')
        $controlLiteral = "'" + $control.Replace("'", "''") + "'"
        $payloadLiteral = "'" + $payload.Replace("'", "''") + "'"
        $worker = $worker.Replace('__RUN_ID__', 'Relay1640-20261213-153000-abcd1234').
            Replace('__MANIFEST_HASH__', $manifestHash).
            Replace('"C:\RelayTestLab\Runs\$id\relay-ui"', $controlLiteral).
            Replace('"C:\RelayTestLab\Runs\$id\scenario-runner"', $payloadLiteral)
        $script:workerExe = $exe
        $script:workerStarted = $false
        $script:workerClosed = $false
        $script:workerLocked = $false
        function Start-Process {
            [CmdletBinding()]
            param($FilePath, $WorkingDirectory, [switch]$PassThru)
            if ($FilePath -ne $script:workerExe) { throw 'Unexpected executable.' }
            $script:workerStarted = $true
            try {
                $write = [IO.File]::Open($FilePath, [IO.FileMode]::Open, [IO.FileAccess]::Write, [IO.FileShare]::None)
                $write.Dispose()
            }
            catch [IO.IOException] { $script:workerLocked = $true }
            $fake = [pscustomobject]@{
                Id = 123; StartTime = [DateTime]::UtcNow; HasExited = $false
                MainWindowHandle = [IntPtr]1; MainWindowTitle = 'Relay'; ExitCode = 0
            }
            $fake | Add-Member -MemberType ScriptMethod -Name Refresh -Value {}
            $fake | Add-Member -MemberType ScriptMethod -Name CloseMainWindow -Value {
                $this.HasExited = $true
                $script:workerClosed = $true
                return $true
            }
            $fake | Add-Member -MemberType ScriptMethod -Name WaitForExit -Value { param($timeout) return $this.HasExited }
            return $fake
        }
        function Unregister-ScheduledTask {
            [CmdletBinding()]
            param($TaskName, [switch]$Confirm)
        }
        & ([scriptblock]::Create($worker))
        $result = Get-Content -LiteralPath (Join-Path $control 'status.json') -Raw | ConvertFrom-Json
        if ($result.State -ne 'STOPPED' -or -not $script:workerStarted -or
            -not $script:workerClosed -or -not $script:workerLocked) {
            throw 'The worker did not verify, lock, launch and gracefully close the synthetic fixture.'
        }
        [IO.File]::WriteAllText($exe, 'changed after manifest creation')
        $script:workerStarted = $false
        $rejected = $false
        try { & ([scriptblock]::Create($worker)) }
        catch {
            if ($_.Exception.Message -notmatch 'Runner file changed before launch') { throw }
            $rejected = $true
        }
        $result = Get-Content -LiteralPath (Join-Path $control 'status.json') -Raw | ConvertFrom-Json
        if (-not $rejected -or $script:workerStarted -or $result.State -ne 'FAILED') {
            throw 'The worker did not block a changed payload before launch.'
        }
    }
    finally {
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction Stop
        Remove-Variable -Name workerExe, workerStarted, workerClosed, workerLocked -Scope Script
    }
}
Write-Output 'PASS: synthetic Relay worker pins payload files, closes gracefully and rejects tampering.'

& {
    Invoke-Expression $bridgeFunction.Extent.Text
    $runId = 'Relay1640-20261213-153000-abcd1234'
    $root = Join-Path ([IO.Path]::GetTempPath()) ('RelayBridgeCollect-' + [Guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $root
    try {
        $guestReportPath = Join-Path $root 'guest-report.json'
        $hostReportPath = Join-Path $root 'host-report.json'
        '{"RunId":"Relay1640-20261213-153000-abcd1234","Suite":"Offline16_4","Result":"PASS","CompletedUtc":"2026-12-13T16:23:57Z"}' |
            Set-Content -LiteralPath $guestReportPath -Encoding UTF8
        $script:testCollectionRoot = $root
        $script:testGuestReportPath = $guestReportPath
        $script:testHostReportPath = $hostReportPath
        function Assert-ApprovedOfflineSuiteRun {
            [pscustomobject]@{
                Report = [pscustomobject]@{ Result = 'RUNNING'; ScenarioReport = $null; GuestRunnerIsRunning = $true }
                HostReportPath = $script:testHostReportPath
                CollectedPath = $script:testCollectionRoot
            }
        }
        function Get-OfflineSuiteGuestStatus { [pscustomobject]@{ Result = 'PASS' } }
        function Invoke-Command {
            [pscustomobject]@{ Name = 'offline-suite-report.json'; Path = $script:testGuestReportPath; Length = 128 }
        }
        function Copy-Item {
            param($FromSession, $Path, $Destination, [switch]$Force)
            [IO.File]::Copy($Path, $Destination, $true)
        }
        $Session = $null
        $response = Invoke-BridgeRequest -Request ([pscustomobject]@{ Operation = 'CollectRun'; RunId = $runId })
        $saved = Get-Content -LiteralPath $hostReportPath -Raw | ConvertFrom-Json
        if (-not $response.Success -or $saved.Result -ne 'PASS' -or
            $saved.CompletedUtc -ne '2026-12-13T16:23:57Z' -or $saved.GuestRunnerIsRunning) {
            throw 'Collection did not persist a completed report when CompletedUtc was initially absent.'
        }
    }
    finally {
        Remove-Item -LiteralPath $root -Recurse -Force
        Remove-Variable -Name testCollectionRoot, testGuestReportPath, testHostReportPath -Scope Script -ErrorAction SilentlyContinue
    }
}
Write-Output 'PASS: collection records completion for an initially running report.'

& {
    $rejected = $false
    try {
        & $testLabPath -UseCurrentTestBaseline -ConfirmNoHostDriveRedirection -ConfirmOnlyDisposableGuestDisks
    }
    catch {
        if ($_.Exception.Message -notmatch 'not installer or EICAR operations') { throw }
        $rejected = $true
    }
    if (-not $rejected) { throw 'Current-baseline mode allowed a legacy installer operation.' }
}
Write-Output 'PASS: an unverified current baseline cannot run installer or EICAR operations.'

& {
    $stageDefinition = $functions['Invoke-TestAssetStage']
    $variables = @($stageDefinition.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.VariableExpressionAst] -and
            $node.VariablePath.UserPath -eq 'GuestRunnerIdentity'
    }, $true))
    if ($variables.Count -ne 0) { throw 'Asset staging refers to an unavailable guest runner identity.' }
}
Write-Output 'PASS: asset staging does not reference runner-only state.'

& {
    $suite = $functions['Invoke-TestLabOfflineSuite']
    $calls = @($suite.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and
            $node.GetCommandName() -eq 'Invoke-Command' -and
            $node.Extent.Text -match 'expectedRunnerSid'
    }, $true))
    if ($calls.Count -ne 1) { throw 'Expected one remote runner invocation.' }
    $argumentParameter = @($calls[0].CommandElements | Where-Object {
        $_ -is [System.Management.Automation.Language.CommandParameterAst] -and $_.ParameterName -eq 'ArgumentList'
    })[0]
    $index = [Array]::IndexOf($calls[0].CommandElements, $argumentParameter)
    $arguments = $calls[0].CommandElements[$index + 1]
    if ($arguments -isnot [System.Management.Automation.Language.ArrayLiteralAst] -or
        $arguments.Elements[-1] -isnot [System.Management.Automation.Language.VariableExpressionAst] -or
        $arguments.Elements[-1].VariablePath.UserPath -ne 'runnerSid') {
        throw 'Runner SID must be passed as a pre-evaluated argument, not a command-mode cast.'
    }
}
Write-Output 'PASS: guest runner SID is passed as an evaluated argument.'

$runnerAst = Get-ParsedScript (Join-Path $PSScriptRoot 'TestLabRunner.ps1')
$clientFunction = @($runnerAst.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Invoke-BridgeClient'
}, $true))[0]
& {
    Invoke-Expression $clientFunction.Extent.Text
    $clientPath = {
        param([switch]$GetRunStatus, [string]$RunId)
        if (-not $GetRunStatus -or $RunId -ne 'Relay1640-20261213-153000-abcd1234') {
            throw 'Named client parameters were not bound.'
        }
        '{"Success":true,"Operation":"GetRunStatus"}'
    }
    $response = Invoke-BridgeClient -Arguments @{
        GetRunStatus = $true
        RunId = 'Relay1640-20261213-153000-abcd1234'
    }
    if ($response.Operation -ne 'GetRunStatus') { throw 'Unexpected client response.' }
}
Write-Output 'PASS: the runner passes named parameters to the Bridge client.'

& {
    Invoke-Expression $clientFunction.Extent.Text
    function Start-Sleep {}
    $script:bridgeRetryCalls = 0
    $clientPath = {
        param([switch]$GetRunStatus, [string]$RunId)
        $script:bridgeRetryCalls++
        if ($script:bridgeRetryCalls -lt 3) {
            throw [TimeoutException]::new('Uplynal limit czasu operacji.')
        }
        '{"Success":true,"Operation":"GetRunStatus"}'
    }
    $response = Invoke-BridgeClient -Arguments @{
        GetRunStatus = $true
        RunId = 'Relay1640-20261213-153000-abcd1234'
    } -RetrySafe
    if ($response.Operation -ne 'GetRunStatus' -or $script:bridgeRetryCalls -ne 3) {
        throw 'A localized timeout was not retried safely.'
    }
    $script:bridgeRetryCalls = 0
    $clientPath = {
        param([switch]$GetRunStatus, [string]$RunId)
        $script:bridgeRetryCalls++
        throw 'invalid run identifier'
    }
    $rejected = $false
    try { Invoke-BridgeClient -Arguments @{ GetRunStatus = $true; RunId = 'invalid' } -RetrySafe }
    catch {
        if ($_.Exception.Message -notmatch 'invalid run identifier') { throw }
        $rejected = $true
    }
    if (-not $rejected -or $script:bridgeRetryCalls -ne 1) {
        throw 'A noncommunication error was incorrectly retried.'
    }
    Remove-Variable -Name bridgeRetryCalls -Scope Script
}
Write-Output 'PASS: retry handles localized communication failures without retrying other errors.'
