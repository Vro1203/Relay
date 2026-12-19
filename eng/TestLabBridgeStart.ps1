#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$RepositoryRoot,
    [Parameter(Mandatory = $true)]
    [string]$ProtectedRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$supervisorStartupLogPath = Join-Path (Join-Path $env:ProgramData 'RelayTestLab\logs') 'supervisor-startup.jsonl'
function Write-SupervisorStartupEvent {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Stage,
        [Parameter()]
        [string]$Message = ''
    )
    $safeMessage = $Message -replace '(?i)(password|passwd|token|secret|credential)\s*[:=]\s*\S+', '$1=[redacted]'
    $event = [pscustomobject]@{
        Utc = [DateTime]::UtcNow.ToString('o')
        Stage = $Stage
        ProcessId = $PID
        Message = $safeMessage
    }
    [IO.File]::AppendAllText($supervisorStartupLogPath,
        (($event | ConvertTo-Json -Compress) + [Environment]::NewLine),
        [Text.UTF8Encoding]::new($false))
}

$startupIdentity = [Security.Principal.WindowsIdentity]::GetCurrent()
Write-SupervisorStartupEvent -Stage 'PROCESS_STARTED' -Message (
    "Identity=$($startupIdentity.Name); PowerShell=$($PSVersionTable.PSVersion); Script=$PSCommandPath")

if ($PSVersionTable.PSVersion.Major -ne 5) {
    throw 'The Test Lab supervisor requires Windows PowerShell 5.1.'
}
Write-SupervisorStartupEvent -Stage 'POWERSHELL_VERSION_VALIDATED'

$protectedRoot = [IO.Path]::GetFullPath($ProtectedRoot)
$configPath = Join-Path $protectedRoot 'config.json'
$sessionCredentialPath = Join-Path $protectedRoot 'session-credentials.bin'
$runnerCredentialPath = Join-Path $protectedRoot 'runner-credentials.bin'
$stateRoot = Join-Path $protectedRoot 'state'
$logPath = Join-Path $protectedRoot 'logs\manager.jsonl'
$lockoutPath = Join-Path $stateRoot 'authentication.locked'
$statusPath = Join-Path $stateRoot 'bridge-status.json'

function Assert-SafeFile {
    param([string]$Path, [long]$MaximumLength)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Required protected file is missing: '$Path'."
    }
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Length -gt $MaximumLength) {
        throw "Protected file is unsafe or oversized: '$Path'."
    }
}

function Get-VerifiedBytes {
    param([string]$Path, [string]$ExpectedHash)
    Assert-SafeFile -Path $Path -MaximumLength 4MB
    $bytes = [IO.File]::ReadAllBytes($Path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $actual = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') }
    finally { $sha.Dispose() }
    if (-not [string]::Equals($actual, $ExpectedHash, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Protected Test Lab script hash mismatch: '$([IO.Path]::GetFileName($Path))'."
    }
    return ,$bytes
}

function Assert-ProtectedScriptAcl {
    param([string]$Path)
    foreach ($candidate in @($Path, (Split-Path -Parent $Path))) {
        $acl = Get-Acl -LiteralPath $candidate -ErrorAction Stop
        if ($candidate -eq (Split-Path -Parent $Path) -and -not $acl.AreAccessRulesProtected) {
            throw "Protected script directory inherits an uncontrolled ACL: '$candidate'."
        }
        $writeRights = [Security.AccessControl.FileSystemRights]::WriteData -bor
            [Security.AccessControl.FileSystemRights]::AppendData -bor
            [Security.AccessControl.FileSystemRights]::WriteExtendedAttributes -bor
            [Security.AccessControl.FileSystemRights]::WriteAttributes -bor
            [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor
            [Security.AccessControl.FileSystemRights]::Delete -bor
            [Security.AccessControl.FileSystemRights]::ChangePermissions -bor
            [Security.AccessControl.FileSystemRights]::TakeOwnership
        foreach ($rule in $acl.Access) {
            if ($rule.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow -or
                ($rule.FileSystemRights -band $writeRights) -eq 0) {
                continue
            }
            $sid = $rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier])
            if ($sid.Value -notin @('S-1-5-18', 'S-1-5-32-544')) {
                throw "A non-administrator can modify a protected Test Lab script or its directory: '$candidate'."
            }
        }
    }
}

function Read-ProtectedCredential {
    param([string]$Path, [ValidateSet('Session', 'Runner')][string]$Role)
    Add-Type -AssemblyName System.Security -ErrorAction Stop
    Assert-SafeFile -Path $Path -MaximumLength 16KB
    $ciphertext = [IO.File]::ReadAllBytes($Path)
    $entropy = [Text.Encoding]::UTF8.GetBytes("Relay.TestLab.PowerShellDirect.v1.$Role")
    $plaintext = $null
    $stream = $null
    $reader = $null
    $password = $null
    $userBytes = $null
    $passwordBytes = $null
    $passwordCharacters = $null
    try {
        $plaintext = [Security.Cryptography.ProtectedData]::Unprotect(
            $ciphertext, $entropy, [Security.Cryptography.DataProtectionScope]::LocalMachine)
        $stream = [IO.MemoryStream]::new($plaintext, $false)
        $reader = [IO.BinaryReader]::new($stream, [Text.Encoding]::Unicode, $true)
        if ($reader.ReadInt32() -ne 1) { throw 'Unsupported encrypted credential format.' }
        $userByteCount = $reader.ReadInt32()
        if ($userByteCount -lt 2 -or $userByteCount -gt 4096 -or ($userByteCount % 2) -ne 0) {
            throw 'Encrypted credential username length is invalid.'
        }
        $userBytes = $reader.ReadBytes($userByteCount)
        if ($userBytes.Length -ne $userByteCount) { throw 'Encrypted credential is truncated.' }
        $userName = [Text.Encoding]::Unicode.GetString($userBytes)
        $passwordCharacterCount = $reader.ReadInt32()
        if ($passwordCharacterCount -lt 1 -or $passwordCharacterCount -gt 2048) {
            throw 'Encrypted credential password length is invalid.'
        }
        $passwordBytes = $reader.ReadBytes($passwordCharacterCount * 2)
        if ($passwordBytes.Length -ne ($passwordCharacterCount * 2) -or $stream.Position -ne $stream.Length) {
            throw 'Encrypted credential payload is truncated or contains trailing data.'
        }
        $passwordCharacters = [Text.Encoding]::Unicode.GetChars($passwordBytes)
        $password = [Security.SecureString]::new()
        foreach ($character in $passwordCharacters) { $password.AppendChar($character) }
        $password.MakeReadOnly()
        $credential = [System.Management.Automation.PSCredential]::new($userName, $password)
        $password = $null
        return $credential
    }
    finally {
        if ($password) { $password.Dispose() }
        if ($reader) { $reader.Dispose() }
        if ($stream) { $stream.Dispose() }
        if ($passwordCharacters) { [Array]::Clear($passwordCharacters, 0, $passwordCharacters.Length) }
        if ($passwordBytes) { [Array]::Clear($passwordBytes, 0, $passwordBytes.Length) }
        if ($userBytes) { [Array]::Clear($userBytes, 0, $userBytes.Length) }
        if ($plaintext) { [Array]::Clear($plaintext, 0, $plaintext.Length) }
        [Array]::Clear($ciphertext, 0, $ciphertext.Length)
        [Array]::Clear($entropy, 0, $entropy.Length)
    }
}

function Write-SupervisorFailure {
    param([string]$Message)
    $safeMessage = $Message -replace '(?i)(password|passwd|token|secret|credential)\s*[:=]\s*\S+', '$1=[redacted]'
    $event = [pscustomobject]@{
        Utc = [DateTime]::UtcNow.ToString('o')
        Kind = 'SUPERVISOR_FAILURE'
        Message = $safeMessage
    }
    $startupLogError = $null
    try { Write-SupervisorStartupEvent -Stage 'FAILURE' -Message $safeMessage }
    catch { $startupLogError = $_.Exception.Message }
    try {
        [IO.File]::AppendAllText($logPath, (($event | ConvertTo-Json -Compress) + [Environment]::NewLine),
            [Text.UTF8Encoding]::new($false))
    }
    catch {
        if ($startupLogError) {
            throw "Could not write supervisor failure to either startup log ('$startupLogError') or manager log ('$($_.Exception.Message)')."
        }
        throw
    }
    if ($startupLogError) {
        throw "Could not write supervisor failure to startup log: $startupLogError"
    }
}

function Test-AuthenticationFailure {
    param([Exception]$Exception)
    $failure = $Exception
    while ($failure) {
        if ($failure -is [UnauthorizedAccessException] -or
            $failure.HResult -eq [int]0x8009030C) {
            return $true
        }
        $failure = $failure.InnerException
    }
    return $false
}

$sessionCredential = $null
$runnerCredential = $null
$session = $null
$runnerSession = $null
try {
    Assert-SafeFile -Path $configPath -MaximumLength 16KB
    $config = Get-Content -LiteralPath $configPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    if ($config.FormatVersion -ne 1 -or
        $config.VmName -cne 'RELAY TEST LAB' -or
        [string]$config.VmId -notmatch '^[0-9a-fA-F-]{36}$' -or
        [string]$config.SupervisorSid -notmatch '^S-1-5-21-(\d+-){3}\d+$' -or
        [string]$config.ClientUserSid -notmatch '^S-1-5-21-(\d+-){3}\d+$') {
        throw 'Protected Test Lab configuration is invalid.'
    }
    Write-SupervisorStartupEvent -Stage 'CONFIG_VALIDATED'
    $expectedProtectedRoot = [IO.Path]::GetFullPath((Join-Path $env:ProgramData 'RelayTestLab'))
    if (-not [string]::Equals($protectedRoot, $expectedProtectedRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Supervisor protected root is not the fixed ProgramData installation directory.'
    }
    foreach ($name in @('Manager', 'Bridge', 'TestLab', 'Start', 'Isolation')) {
        if ([string]$config.ExpectedHashes.$name -notmatch '^[0-9A-Fa-f]{64}$') {
            throw "Protected hash pin '$name' is missing or invalid."
        }
    }

    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if ($identity.User.Value -ne [string]$config.SupervisorSid) {
        throw 'The supervisor task ran under an unexpected Windows identity.'
    }
    if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'The supervisor account must not be a local administrator.'
    }
    $hyperVAdministratorsSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-578')
    if (@($identity.Groups | Where-Object { $_.Value -eq $hyperVAdministratorsSid.Value }).Count -eq 0) {
        throw 'The supervisor identity is no longer a member of Hyper-V Administrators.'
    }
    if (Test-Path -LiteralPath $lockoutPath -PathType Leaf) {
        throw 'PowerShell Direct is locked after repeated authentication failures. Reconfigure credentials locally.'
    }
    if (-not (Test-Path -LiteralPath $stateRoot -PathType Container) -or
        -not (Test-Path -LiteralPath (Split-Path -Parent $logPath) -PathType Container)) {
        throw 'Protected supervisor state or log directory is missing.'
    }
    Write-SupervisorStartupEvent -Stage 'IDENTITY_AND_STATE_VALIDATED'
    if (Test-Path -LiteralPath $statusPath -PathType Leaf) {
        if ((Get-Item -LiteralPath $statusPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'The prior supervisor status marker is unsafe.'
        }
        Remove-Item -LiteralPath $statusPath -Force -ErrorAction Stop
    }

    $repositoryRoot = [IO.Path]::GetFullPath($RepositoryRoot)
    if (-not [string]::Equals($repositoryRoot, [string]$config.RepositoryRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The configured repository root changed. Reinstall the supervisor after reviewing the update.'
    }
    $protectedScriptsRoot = Join-Path $protectedRoot 'eng'
    $managerPath = Join-Path $protectedScriptsRoot 'TestLabBridgeManager.ps1'
    $bridgePath = Join-Path $protectedScriptsRoot 'TestLabBridge.ps1'
    $testLabPath = Join-Path $protectedScriptsRoot 'TestLab.ps1'
    $isolationPath = Join-Path $protectedScriptsRoot 'TestLabVmIsolation.ps1'
    $startBytes = Get-VerifiedBytes -Path $PSCommandPath -ExpectedHash ([string]$config.ExpectedHashes.Start)
    [Array]::Clear($startBytes, 0, $startBytes.Length)
    Assert-ProtectedScriptAcl -Path $PSCommandPath
    Assert-ProtectedScriptAcl -Path $managerPath
    Assert-ProtectedScriptAcl -Path $bridgePath
    Assert-ProtectedScriptAcl -Path $testLabPath
    Assert-ProtectedScriptAcl -Path $isolationPath
    Assert-ProtectedScriptAcl -Path $configPath
    Assert-ProtectedScriptAcl -Path $sessionCredentialPath
    Assert-ProtectedScriptAcl -Path $runnerCredentialPath
    $managerBytes = Get-VerifiedBytes -Path $managerPath -ExpectedHash ([string]$config.ExpectedHashes.Manager)
    $managerSource = [Text.UTF8Encoding]::new($false, $true).GetString($managerBytes).TrimStart([char]0xFEFF)
    $managerScript = [scriptblock]::Create($managerSource)
    [Array]::Clear($managerBytes, 0, $managerBytes.Length)
    $isolationBytes = Get-VerifiedBytes -Path $isolationPath -ExpectedHash ([string]$config.ExpectedHashes.Isolation)
    $isolationSource = [Text.UTF8Encoding]::new($false, $true).GetString($isolationBytes).TrimStart([char]0xFEFF)
    $isolationVerifier = [scriptblock]::Create($isolationSource)
    [Array]::Clear($isolationBytes, 0, $isolationBytes.Length)
    Write-SupervisorStartupEvent -Stage 'PROTECTED_SCRIPTS_VALIDATED'

    $sessionCredential = Read-ProtectedCredential -Path $sessionCredentialPath -Role Session
    $runnerCredential = Read-ProtectedCredential -Path $runnerCredentialPath -Role Runner
    Write-SupervisorStartupEvent -Stage 'CREDENTIALS_DECRYPTED'
    $vmId = [Guid]$config.VmId
    $vm = Get-VM -Id $vmId -ErrorAction Stop
    if ($vm.Id -ne $vmId -or $vm.Name -cne 'RELAY TEST LAB') {
        throw 'The pinned Test Lab VM identity changed.'
    }
    $vm = & $isolationVerifier -VmId $vmId
    Write-SupervisorStartupEvent -Stage 'VM_ISOLATION_VALIDATED' -Message "VmId=$vmId"
    if ($vm.State -eq 'Off' -or $vm.State -eq 'Saved') {
        Start-VM -VM $vm -ErrorAction Stop | Out-Null
        $deadline = [DateTime]::UtcNow.AddMinutes(5)
        do {
            Start-Sleep -Seconds 5
            $vm = Get-VM -Id $vmId -ErrorAction Stop
        } while ($vm.State -ne 'Running' -and [DateTime]::UtcNow -lt $deadline)
    }
    elseif ($vm.State -eq 'Paused') {
        Resume-VM -VM $vm -ErrorAction Stop | Out-Null
        $deadline = [DateTime]::UtcNow.AddMinutes(2)
        do {
            Start-Sleep -Seconds 5
            $vm = Get-VM -Id $vmId -ErrorAction Stop
        } while ($vm.State -ne 'Running' -and [DateTime]::UtcNow -lt $deadline)
    }
    if ($vm.State -ne 'Running') {
        throw "The Test Lab VM did not reach Running (current state '$($vm.State)')."
    }
    $vm = & $isolationVerifier -VmId $vmId

    $authenticationFailures = 0
    $transientFailures = 0
    $retryDelay = 5
    while ($true) {
        try {
            $session = New-PSSession -VMId $vmId -Credential $sessionCredential -ErrorAction Stop
            $runnerSession = New-PSSession -VMId $vmId -Credential $runnerCredential -ErrorAction Stop
            Write-SupervisorStartupEvent -Stage 'POWERSHELL_DIRECT_CONNECTED'
            break
        }
        catch {
            $failure = $_
            if ($runnerSession) { Remove-PSSession -Session $runnerSession -ErrorAction Continue; $runnerSession = $null }
            if ($session) { Remove-PSSession -Session $session -ErrorAction Continue; $session = $null }
            if (Test-AuthenticationFailure -Exception $failure.Exception) {
                $authenticationFailures++
            }
            else {
                $transientFailures++
            }
            if ($authenticationFailures -ge 3) {
                [IO.File]::WriteAllText($lockoutPath, [DateTime]::UtcNow.ToString('o'),
                    [Text.UTF8Encoding]::new($false))
                throw 'PowerShell Direct failed three times; the account is locked out from automatic retries.'
            }
            if ($transientFailures -ge 20) {
                throw 'PowerShell Direct did not become available after twenty transient retries.'
            }
            Start-Sleep -Seconds $retryDelay
            $retryDelay = [Math]::Min(30, $retryDelay * 2)
        }
    }

    Write-SupervisorStartupEvent -Stage 'BRIDGE_MANAGER_STARTING'
    & $managerScript `
        -Session $session `
        -RunnerSession $runnerSession `
        -IsolationVerifier $isolationVerifier `
        -RepositoryRoot $repositoryRoot `
        -ProtectedScriptsRoot $protectedRoot `
        -ManagerLogPath $logPath `
        -AuthenticationLockoutPath $lockoutPath `
        -SupervisorStatusPath $statusPath `
        -ClientUserSid ([string]$config.ClientUserSid) `
        -ExpectedBridgeSHA256 ([string]$config.ExpectedHashes.Bridge) `
        -ExpectedTestLabSHA256 ([string]$config.ExpectedHashes.TestLab) `
        -UseCurrentTestBaseline `
        -ConfirmNoHostDriveRedirection `
        -ConfirmOnlyDisposableGuestDisks `
        -ReconnectCredential $sessionCredential `
        -ReconnectRunnerCredential $runnerCredential `
        -ReconnectVmId $vmId
}
catch {
    $failure = $_
    try { Write-SupervisorFailure -Message $failure.Exception.Message }
    catch { Write-Error "Could not write the supervisor failure event: $($_.Exception.Message)" -ErrorAction Continue }
    throw $failure
}
finally {
    if ($runnerSession) { Remove-PSSession -Session $runnerSession -ErrorAction Continue }
    if ($session) { Remove-PSSession -Session $session -ErrorAction Continue }
    if ($sessionCredential -and $sessionCredential.Password) { $sessionCredential.Password.Dispose() }
    if ($runnerCredential -and $runnerCredential.Password) { $runnerCredential.Password.Dispose() }
    $sessionCredential = $null
    $runnerCredential = $null
}
