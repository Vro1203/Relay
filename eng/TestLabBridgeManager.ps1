#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [System.Management.Automation.Runspaces.PSSession]$Session,
    [Parameter(Mandatory = $true)]
    [System.Management.Automation.Runspaces.PSSession]$RunnerSession,
    [Parameter(Mandatory = $true)]
    [scriptblock]$IsolationVerifier,
    [Parameter(Mandatory = $true)]
    [string]$RepositoryRoot,
    [Parameter()]
    [string]$ProtectedScriptsRoot,
    [Parameter()]
    [string]$ManagerLogPath,
    [Parameter()]
    [string]$AuthenticationLockoutPath,
    [Parameter()]
    [string]$SupervisorStatusPath,
    [Parameter()]
    [string]$ClientUserSid,
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string]$ExpectedBridgeSHA256,
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string]$ExpectedTestLabSHA256,
    [Parameter()]
    [switch]$UseCurrentTestBaseline,
    [Parameter()]
    [switch]$ConfirmCleanCheckpointApplied,
    [Parameter(Mandatory = $true)]
    [switch]$ConfirmNoHostDriveRedirection,
    [Parameter(Mandatory = $true)]
    [switch]$ConfirmOnlyDisposableGuestDisks,
    [Parameter()]
    [System.Management.Automation.PSCredential]$ReconnectCredential,
    [Parameter()]
    [System.Management.Automation.PSCredential]$ReconnectRunnerCredential,
    [Parameter()]
    [Guid]$ReconnectVmId
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Get-ApprovedBridgeBytes {
    param([string]$Path, [string]$ExpectedHash)
    $bytes = [IO.File]::ReadAllBytes($Path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $actual = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') }
    finally { $sha.Dispose() }
    if (-not [string]::Equals($actual, $ExpectedHash, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Bridge SHA-256 mismatch; independently approve the changed privileged code before restarting.'
    }
    return ,$bytes
}

function Write-ManagerEvent {
    param([string]$Kind, [string]$Message)
    $safeMessage = $Message -replace '(?i)(password|passwd|token|secret|credential)\s*[:=]\s*\S+', '$1=[redacted]'
    $event = [pscustomobject]@{
        Utc = [DateTime]::UtcNow.ToString('o')
        Kind = $Kind
        Message = $safeMessage
    }
    [IO.File]::AppendAllText($script:managerLogPath,
        (($event | ConvertTo-Json -Compress) + [Environment]::NewLine), [Text.UTF8Encoding]::new($false))
}

function Test-ManagerAuthenticationFailure {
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

function Connect-TestLabSessions {
    param(
        [Guid]$VmId,
        [System.Management.Automation.PSCredential]$Credential,
        [System.Management.Automation.PSCredential]$RunnerCredential,
        [scriptblock]$IsolationVerifier
    )
    if (-not $IsolationVerifier) {
        throw 'A pinned VM isolation verifier is required before starting or reconnecting.'
    }
    $delay = 30
    $authenticationFailures = 0
    $transientFailures = 0
    while ($true) {
        $session = $null
        $runner = $null
        $authenticationAttempted = $false
        try {
            $vm = & $IsolationVerifier -VmId $VmId
            if ($vm.Name -cne 'RELAY TEST LAB' -or $vm.Id -ne $VmId) {
                throw [Security.SecurityException]::new('The pinned Test Lab VM identity changed.')
            }
            if ($vm.State -eq 'Off' -or $vm.State -eq 'Saved') {
                Write-ManagerEvent 'VM_START' "Starting the pinned Test Lab VM from state '$($vm.State)'."
                Start-VM -VM $vm -ErrorAction Stop | Out-Null
                $deadline = [DateTime]::UtcNow.AddMinutes(5)
                do {
                    Start-Sleep -Seconds 5
                    $vm = & $IsolationVerifier -VmId $VmId
                    if ($vm.Name -cne 'RELAY TEST LAB' -or $vm.Id -ne $VmId) {
                        throw [Security.SecurityException]::new('The pinned Test Lab VM identity changed while starting.')
                    }
                } while ($vm.State -ne 'Running' -and [DateTime]::UtcNow -lt $deadline)
                if ($vm.State -ne 'Running') {
                    throw [TimeoutException]::new('The pinned Test Lab VM did not reach Running within five minutes.')
                }
            }
            elseif ($vm.State -eq 'Paused') {
                Write-ManagerEvent 'VM_RESUME' 'Resuming the pinned Test Lab VM from Paused state.'
                Resume-VM -VM $vm -ErrorAction Stop | Out-Null
                $deadline = [DateTime]::UtcNow.AddMinutes(2)
                do {
                    Start-Sleep -Seconds 5
                    $vm = Get-VM -Id $VmId -ErrorAction Stop
                } while ($vm.State -ne 'Running' -and [DateTime]::UtcNow -lt $deadline)
                if ($vm.State -ne 'Running') {
                    throw [TimeoutException]::new('The pinned Test Lab VM did not resume within two minutes.')
                }
            }
            elseif ($vm.State -ne 'Running') {
                throw [InvalidOperationException]::new("The pinned Test Lab VM is in unsupported state '$($vm.State)'.")
            }
            $vm = & $IsolationVerifier -VmId $VmId
            if ($vm.State -ne 'Running') {
                throw [InvalidOperationException]::new('The isolated Test Lab VM is not running before PowerShell Direct authentication.')
            }
            $authenticationAttempted = $true
            $session = New-PSSession -VMId $VmId -Credential $Credential -ErrorAction Stop
            $runner = New-PSSession -VMId $VmId -Credential $RunnerCredential -ErrorAction Stop
            Write-ManagerEvent 'SESSION_RESTORED' 'Both PowerShell Direct sessions were reconnected; baseline must be revalidated.'
            Write-Host 'Relay Test Lab: both PowerShell Direct sessions reconnected.'
            return [pscustomobject]@{ Session = $session; RunnerSession = $runner }
        }
        catch {
            if ($runner) { Remove-PSSession -Session $runner -ErrorAction Stop }
            if ($session) { Remove-PSSession -Session $session -ErrorAction Stop }
            if ($_.Exception -is [Security.SecurityException]) { throw }
            $isAuthenticationFailure = Test-ManagerAuthenticationFailure -Exception $_.Exception
            if ($isAuthenticationFailure -and -not $authenticationAttempted) { throw }
            if ($isAuthenticationFailure) {
                $authenticationFailures++
                if ($authenticationFailures -ge 3) {
                    Write-ManagerEvent 'SESSION_RETRY_STOPPED' 'PowerShell Direct failed three times; stopping to avoid repeated authentication attempts.'
                    $lockoutVariable = Get-Variable -Name authenticationLockoutPath -Scope Script -ErrorAction SilentlyContinue
                    $lockoutPath = if ($lockoutVariable) { [string]$lockoutVariable.Value } else { $null }
                    if (-not [string]::IsNullOrWhiteSpace($lockoutPath)) {
                        $lockoutDirectory = Split-Path -Parent $lockoutPath
                        if (-not (Test-Path -LiteralPath $lockoutDirectory -PathType Container) -or
                            ((Get-Item -LiteralPath $lockoutDirectory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                            ((Test-Path -LiteralPath $lockoutPath -PathType Leaf) -and
                                ((Get-Item -LiteralPath $lockoutPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint))) {
                            throw 'Authentication lockout state path is missing or unsafe.'
                        }
                        [IO.File]::WriteAllText(
                            $lockoutPath,
                            [DateTime]::UtcNow.ToString('o'),
                            [Text.UTF8Encoding]::new($false))
                    }
                    throw 'PowerShell Direct failed three times; automatic reconnection stopped to protect the guest account.'
                }
            }
            else {
                $transientFailures++
                if ($transientFailures -ge 20) {
                    Write-ManagerEvent 'SESSION_RETRY_STOPPED' 'PowerShell Direct readiness retry limit reached; no further credential attempts will be made.'
                    throw 'PowerShell Direct did not become available after twenty transient retries.'
                }
            }
            Write-ManagerEvent 'SESSION_RETRY' ("PowerShell Direct is unavailable ({0}); retrying in {1} seconds." -f $_.Exception.GetType().Name, $delay)
            Start-Sleep -Seconds $delay
            $delay = [Math]::Min(60, $delay * 2)
        }
    }
}

function Invoke-SupervisedBridge {
    param(
        [scriptblock]$Bridge,
        [hashtable]$Arguments,
        $Session,
        $RunnerSession,
        [Guid]$VmId,
        [System.Management.Automation.PSCredential]$ReconnectCredential,
        [System.Management.Automation.PSCredential]$ReconnectRunnerCredential,
        [scriptblock]$IsolationVerifier,
        [int]$MaximumFailures = 3
    )
    $failures = 0
    $ownedSessions = @()
    try {
    while ($true) {
        if ($Session.State -ne 'Opened' -or $RunnerSession.State -ne 'Opened') {
            Write-ManagerEvent 'SESSION_UNAVAILABLE' "Session=$($Session.State); RunnerSession=$($RunnerSession.State)."
            if (-not $ReconnectCredential -or -not $ReconnectRunnerCredential -or $VmId -eq [Guid]::Empty) {
                throw 'PowerShell Direct session is no longer open. Reauthentication may be necessary; no credentials were saved.'
            }
            foreach ($owned in $ownedSessions) { Remove-PSSession -Session $owned -ErrorAction Stop }
            $ownedSessions = @()
            $connections = Connect-TestLabSessions -VmId $VmId -Credential $ReconnectCredential `
                -RunnerCredential $ReconnectRunnerCredential -IsolationVerifier $IsolationVerifier
            $Session = $connections.Session
            $RunnerSession = $connections.RunnerSession
            $ownedSessions = @($Session, $RunnerSession)
            $Arguments.Session = $Session
            $Arguments.RunnerSession = $RunnerSession
            $Arguments.ConfirmCleanCheckpointApplied = $false
            $Arguments.UseCurrentTestBaseline = $true
            $failures = 0
        }
        $uptime = [Diagnostics.Stopwatch]::StartNew()
        try {
            Write-ManagerEvent 'START' 'Starting the previously approved bridge bytes.'
            & $Bridge @Arguments
            throw 'Bridge returned unexpectedly.'
        }
        catch {
            $uptime.Stop()
            if ($uptime.Elapsed -ge [TimeSpan]::FromMinutes(5)) { $failures = 0 }
            $failure = $_.Exception
            $cause = $failure
            while ($cause.InnerException) { $cause = $cause.InnerException }
            Write-ManagerEvent 'FAIL' ("{0}: {1}" -f $cause.GetType().FullName, $cause.Message)
            if ($failure.Message -match 'RelayTestLabSessionUnavailable' -and
                $ReconnectCredential -and $ReconnectRunnerCredential) {
                $Session = [pscustomobject]@{ State = 'Disconnected' }
                continue
            }
            if ($cause -is [UnauthorizedAccessException]) {
                throw 'Bridge access was denied. An existing pipe or an ACL may be responsible; no process was stopped. Inspect the protected manager log.'
            }
            $failures++
            if ($failures -ge $MaximumFailures) {
                throw "Bridge failed $failures times; automatic restart stopped. Inspect the protected manager log."
            }
            Start-Sleep -Seconds (2 * $failures)
        }
    }
    }
    finally {
        foreach ($owned in $ownedSessions) { Remove-PSSession -Session $owned -ErrorAction Continue }
    }
}

if ($PSVersionTable.PSVersion.Major -ne 5) {
    throw 'Start the manager using Windows PowerShell 5.1.'
}
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$hyperVAdministratorsSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-578')
$isHyperVAdministrator = @($identity.Groups | Where-Object { $_.Value -eq $hyperVAdministratorsSid.Value }).Count -gt 0
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -and
    -not $isHyperVAdministrator) {
    throw 'The manager requires an administrator token or membership in Hyper-V Administrators.'
}
if (($UseCurrentTestBaseline -eq $ConfirmCleanCheckpointApplied) -or
    -not $ConfirmNoHostDriveRedirection -or -not $ConfirmOnlyDisposableGuestDisks) {
    throw 'Choose exactly one baseline and confirm the isolation conditions.'
}
if ([bool]$ReconnectCredential -ne [bool]$ReconnectRunnerCredential) {
    throw 'Automatic reconnection requires both PowerShell Direct credentials.'
}
$vmId = [Guid]::Empty
if ($ReconnectCredential) {
    if ($ReconnectVmId -eq [Guid]::Empty) { throw 'Automatic reconnection requires the original VM identity.' }
    $vm = Get-VM -Id $ReconnectVmId -ErrorAction Stop
    if ($vm.Name -cne 'RELAY TEST LAB' -or $vm.Id -ne $ReconnectVmId) {
        throw 'The original Test Lab VM identity does not match.'
    }
    $vmId = $ReconnectVmId
}

$repositoryRoot = [IO.Path]::GetFullPath($RepositoryRoot)
if ([string]::IsNullOrWhiteSpace($ProtectedScriptsRoot)) {
    $ProtectedScriptsRoot = $repositoryRoot
}
$ProtectedScriptsRoot = [IO.Path]::GetFullPath($ProtectedScriptsRoot)
$bridgeBytes = Get-ApprovedBridgeBytes -Path (Join-Path $ProtectedScriptsRoot 'eng\TestLabBridge.ps1') `
    -ExpectedHash $ExpectedBridgeSHA256
$bridgeSource = [Text.UTF8Encoding]::new($false, $true).GetString($bridgeBytes).TrimStart([char]0xFEFF)
$approvedBridge = [scriptblock]::Create($bridgeSource)
$script:authenticationLockoutPath = $AuthenticationLockoutPath

$mutexSecurity = [Security.AccessControl.MutexSecurity]::new()
$mutexSecurity.SetAccessRuleProtection($true, $false)
$mutexUser = [Security.Principal.WindowsIdentity]::GetCurrent().User
$mutexSecurity.AddAccessRule([Security.AccessControl.MutexAccessRule]::new(
    $mutexUser, [Security.AccessControl.MutexRights]::FullControl,
    [Security.AccessControl.AccessControlType]::Allow))
$created = $false
$mutex = [Threading.Mutex]::new($true, 'Global\RelayTestLab-16.4-Manager', [ref]$created, $mutexSecurity)
if (-not $created) {
    $mutex.Dispose()
    throw 'Another TestLab Bridge Manager already exists; no process was stopped.'
}

try {
    if ([string]::IsNullOrWhiteSpace($ManagerLogPath)) {
        $logDirectory = Join-Path $env:ProgramData ('RelayTestLabManager-' + [Guid]::NewGuid().ToString('N'))
        $acl = [Security.AccessControl.DirectorySecurity]::new()
        $acl.SetAccessRuleProtection($true, $false)
        $admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
        $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
        $acl.SetOwner($admins)
        $inherit = [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit
        foreach ($sid in @($admins, $system)) {
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
                $sid, [Security.AccessControl.FileSystemRights]::FullControl, $inherit,
                [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow))
        }
        if (Test-Path -LiteralPath $logDirectory) { throw 'Protected manager log directory already exists.' }
        [IO.Directory]::CreateDirectory($logDirectory, $acl) | Out-Null
        if ((Get-Item -LiteralPath $logDirectory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Protected manager log directory cannot be a reparse point.'
        }
        $script:managerLogPath = Join-Path $logDirectory 'manager.jsonl'
        Write-Host "Protected manager log: $script:managerLogPath"
    }
    else {
        $script:managerLogPath = [IO.Path]::GetFullPath($ManagerLogPath)
        $logDirectory = Split-Path -Parent $script:managerLogPath
        if (-not (Test-Path -LiteralPath $logDirectory -PathType Container) -or
            ((Get-Item -LiteralPath $logDirectory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The pre-provisioned manager log directory is missing or unsafe.'
        }
        if ((Test-Path -LiteralPath $script:managerLogPath -PathType Leaf) -and
            ((Get-Item -LiteralPath $script:managerLogPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The manager log file cannot be a reparse point.'
        }
    }
    $parameters = @{
        Session = $Session
        RunnerSession = $RunnerSession
        RepositoryRoot = $repositoryRoot
        ProtectedScriptsRoot = $ProtectedScriptsRoot
        PinnedVmId = $vmId
        SupervisorStatusPath = $SupervisorStatusPath
        ClientUserSid = $ClientUserSid
        ExpectedTestLabSHA256 = $ExpectedTestLabSHA256
        UseCurrentTestBaseline = $UseCurrentTestBaseline
        ConfirmCleanCheckpointApplied = $ConfirmCleanCheckpointApplied
        ConfirmNoHostDriveRedirection = $ConfirmNoHostDriveRedirection
        ConfirmOnlyDisposableGuestDisks = $ConfirmOnlyDisposableGuestDisks
    }
    Invoke-SupervisedBridge -Bridge $approvedBridge -Arguments $parameters `
        -Session $Session -RunnerSession $RunnerSession -VmId $vmId `
        -ReconnectCredential $ReconnectCredential -ReconnectRunnerCredential $ReconnectRunnerCredential `
        -IsolationVerifier $IsolationVerifier
}
finally {
    $mutex.ReleaseMutex()
    $mutex.Dispose()
}
