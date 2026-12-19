#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [System.Management.Automation.Runspaces.PSSession]$Session,

    [Parameter()]
    [System.Management.Automation.Runspaces.PSSession]$RunnerSession,

    [Parameter(Mandatory = $true)]
    [string]$RepositoryRoot,
    [Parameter()]
    [string]$ProtectedScriptsRoot,
    [Parameter()]
    [Guid]$PinnedVmId,
    [Parameter()]
    [string]$SupervisorStatusPath,
    [Parameter()]
    [string]$ClientUserSid,

    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string]$ExpectedTestLabSHA256,

    [Parameter()]
    [switch]$ConfirmCleanCheckpointApplied,

    [Parameter()]
    [switch]$UseCurrentTestBaseline,

    [Parameter()]
    [switch]$ConfirmNoHostDriveRedirection,

    [Parameter()]
    [switch]$ConfirmOnlyDisposableGuestDisks
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($PSVersionTable.PSVersion.Major -ne 5) {
    throw 'Start the protected bridge using Windows PowerShell 5.1.'
}

$repositoryRoot = [IO.Path]::GetFullPath($RepositoryRoot)
if ([string]::IsNullOrWhiteSpace($ProtectedScriptsRoot)) {
    $ProtectedScriptsRoot = $repositoryRoot
}
$ProtectedScriptsRoot = [IO.Path]::GetFullPath($ProtectedScriptsRoot)
$testLabSourcePath = Join-Path $ProtectedScriptsRoot 'eng\TestLab.ps1'
$pipeName = 'RelayTestLab-16.4'
$distributionRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts\distribution')).TrimEnd('\') + '\'
$testLabArtifactsRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts\testlab')).TrimEnd('\') + '\'
$testLabInputsRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts\testlab-inputs')).TrimEnd('\') + '\'
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if ([string]::IsNullOrWhiteSpace($ClientUserSid)) {
    $ClientUserSid = $identity.User.Value
}
try {
    $clientUserSecurityIdentifier = [Security.Principal.SecurityIdentifier]::new($ClientUserSid)
}
catch {
    throw 'The allowed Bridge client SID is invalid.'
}
$hyperVAdministratorsSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-578')
$isHyperVAdministrator = @($identity.Groups | Where-Object { $_.Value -eq $hyperVAdministratorsSid.Value }).Count -gt 0
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -and
    -not $isHyperVAdministrator) {
    throw 'Start the bridge as an administrator or a member of Hyper-V Administrators.'
}

if (($ConfirmCleanCheckpointApplied -eq $UseCurrentTestBaseline) -or
    -not $ConfirmNoHostDriveRedirection -or
    -not $ConfirmOnlyDisposableGuestDisks) {
    throw 'Choose exactly one baseline mode and confirm no host-drive redirection and disposable guest disks before starting the bridge.'
}
if ($Session.State -ne 'Opened') {
    throw "The supplied PowerShell Direct session is not open (state: $($Session.State))."
}

$vms = @(Get-VM -Name 'RELAY TEST LAB' -ErrorAction Stop)
if ($vms.Count -ne 1 -or ($PinnedVmId -ne [Guid]::Empty -and $vms[0].Id -ne $PinnedVmId)) {
    throw 'The configured Test Lab VM identity does not match exactly one existing VM.'
}
$vm = $vms[0]
$PinnedVmId = $vm.Id
$checkpoints = @(Get-VMSnapshot -VM $vm -Name 'RELAY LAB READY' -ErrorAction Stop)
if ($checkpoints.Count -ne 1) {
    throw "Expected exactly one 'RELAY LAB READY' checkpoint for 'RELAY TEST LAB'. No checkpoint is restored by this script."
}
$checkpointId = [string]$checkpoints[0].Id

$guestName = Invoke-Command -Session $Session -ErrorAction Stop -ScriptBlock {
    (Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop).Name
}
if ($guestName -ne 'RELAY-TEST-LAB') {
    throw "The supplied session targets '$guestName', not RELAY-TEST-LAB."
}
$runnerGuestName = $null
$runnerIdentity = $null
if ($RunnerSession) {
    if ($RunnerSession.State -ne 'Opened') {
        throw "The supplied RunnerSession is not open (state: $($RunnerSession.State))."
    }
    $runnerGuestIdentity = Invoke-Command -Session $RunnerSession -ErrorAction Stop -ScriptBlock {
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        $adminSid = 'S-1-5-32-544'
        $tokenHasAdminSid = @($identity.Groups | Where-Object { $_.Value -eq $adminSid }).Count -gt 0
        Add-Type -AssemblyName System.DirectoryServices.AccountManagement -ErrorAction Stop
        $context = [System.DirectoryServices.AccountManagement.PrincipalContext]::new(
            [System.DirectoryServices.AccountManagement.ContextType]::Machine)
        $account = $null
        $groups = $null
        try {
            $account = [System.DirectoryServices.AccountManagement.UserPrincipal]::FindByIdentity(
                $context, [System.DirectoryServices.AccountManagement.IdentityType]::Sid, $identity.User.Value)
            if (-not $account -or $account.SamAccountName -ne 'RelayTestRunner') {
                throw 'Runner must be the local RelayTestRunner account.'
            }
            $groups = $account.GetAuthorizationGroups()
            $accountHasAdminSid = @($groups | Where-Object { $_.Sid -and $_.Sid.Value -eq $adminSid }).Count -gt 0
        }
        finally {
            if ($groups) { $groups.Dispose() }
            if ($account) { $account.Dispose() }
            $context.Dispose()
        }
        [pscustomobject]@{
            ComputerName = (Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop).Name
            Name = $identity.Name
            Sid = $identity.User.Value
            IsAdministrator = ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or
                $tokenHasAdminSid -or $accountHasAdminSid)
        }
    }
    if ($runnerGuestIdentity.ComputerName -ne 'RELAY-TEST-LAB' -or
        [bool]$runnerGuestIdentity.IsAdministrator -or
        [string]::IsNullOrWhiteSpace([string]$runnerGuestIdentity.Sid)) {
        throw 'RunnerSession must use the local non-administrator RelayTestRunner account in RELAY-TEST-LAB.'
    }
    $runnerGuestName = [string]$runnerGuestIdentity.Name
    $runnerIdentity = [pscustomobject]@{
        Name = $runnerGuestName
        Sid = [string]$runnerGuestIdentity.Sid
        IsAdministrator = [bool]$runnerGuestIdentity.IsAdministrator
    }
}

function Assert-TestLabSourceHash {
    param([byte[]]$Bytes, [string]$ExpectedHash)
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try {
        $actualHash = [BitConverter]::ToString($sha256.ComputeHash($Bytes)).Replace('-', '')
    }
    finally {
        $sha256.Dispose()
    }
    if (-not [string]::Equals($actualHash, $ExpectedHash, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'TestLab.ps1 does not match the independently supplied approved SHA-256. Refusing elevated execution.'
    }
    return $actualHash
}
$testLabSourceBytes = [IO.File]::ReadAllBytes($testLabSourcePath)
$testLabHash = Assert-TestLabSourceHash -Bytes $testLabSourceBytes -ExpectedHash $ExpectedTestLabSHA256
$testLabSource = [Text.UTF8Encoding]::new($false, $true).GetString($testLabSourceBytes).TrimStart([char]0xFEFF)
$testLabScript = [scriptblock]::Create($testLabSource)

function Assert-ApprovedTestLabSource {
    $currentBytes = [IO.File]::ReadAllBytes($testLabSourcePath)
    $null = Assert-TestLabSourceHash -Bytes $currentBytes -ExpectedHash $testLabHash
}

function Resolve-ApprovedPath {
    param(
        [Parameter(Mandatory = $true)][string]$RelativePath,
        [Parameter(Mandatory = $true)][string]$AllowedRoot,
        [Parameter(Mandatory = $true)][ValidateSet('Leaf', 'Container')][string]$PathType
    )

    if ([IO.Path]::IsPathRooted($RelativePath) -or
        $RelativePath -match '(^|[\\/])\.\.([\\/]|$)' -or
        $RelativePath.Contains(':')) {
        throw 'Bridge paths must be relative to the repository and cannot traverse outside the approved artifact folder.'
    }

    $resolvedPath = [IO.Path]::GetFullPath((Join-Path $repositoryRoot $RelativePath))
    $allowedRootPath = [IO.Path]::GetFullPath($AllowedRoot).TrimEnd('\')
    $allowedPrefix = $allowedRootPath + '\'
    if (-not $resolvedPath.StartsWith($allowedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Requested artifact is outside its approved repository artifact folder.'
    }
    if (-not (Test-Path -LiteralPath $resolvedPath -PathType $PathType)) {
        throw "Approved artifact path does not exist as a ${PathType}: '$RelativePath'."
    }

    $pathEntries = @()
    $currentPath = $resolvedPath
    while ($currentPath.StartsWith($allowedPrefix, [StringComparison]::OrdinalIgnoreCase) -or
        [string]::Equals($currentPath, $allowedRootPath, [StringComparison]::OrdinalIgnoreCase)) {
        $currentEntry = Get-Item -LiteralPath $currentPath -Force -ErrorAction Stop
        if ($currentEntry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Reparse points are not accepted in bridged artifact paths.'
        }
        $pathEntries += $currentEntry
        if ([string]::Equals($currentPath, $allowedRootPath, [StringComparison]::OrdinalIgnoreCase)) {
            break
        }
        $currentPath = Split-Path -Parent $currentPath
    }
    if ($PathType -eq 'Container') {
        $pathEntries += @(Get-ChildItem -LiteralPath $resolvedPath -Recurse -Force)
    }
    if (@($pathEntries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count -gt 0) {
        throw 'Reparse points are not accepted in bridged artifact paths.'
    }

    return $resolvedPath
}

function Assert-ApprovedStagedAssetRun {
    param(
        [Parameter(Mandatory = $true)][string]$RunId,
        [Parameter(Mandatory = $true)][ValidateSet('SHIELD', 'WALKI', 'UPDATES')][string]$AssetSet
    )

    if ($RunId -notmatch '^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$') {
        throw "Invalid staged asset RunId for '$AssetSet'."
    }
    $relativeReport = Join-Path (Join-Path (Join-Path 'artifacts\testlab' $RunId) 'collected') 'host-report.json'
    $reportPath = Resolve-ApprovedPath -RelativePath $relativeReport -AllowedRoot $testLabArtifactsRoot -PathType Leaf
    $stageReport = Get-Content -LiteralPath $reportPath -Raw -ErrorAction Stop | ConvertFrom-Json
    $destination = [string]$stageReport.GuestDestination
    $destinationValue = $stageReport.GuestDestination.PSObject.Properties['value']
    if ($destinationValue) {
        $destination = [string]$destinationValue.Value
    }
    $expectedDestination = Join-Path (Join-Path (Join-Path 'C:\RelayTestLab' 'TestInputs') $AssetSet) $RunId
    if ($stageReport.Result -ne 'PASS' -or
        $stageReport.Operation -ne 'StageTestAssets' -or
        $stageReport.RunId -ne $RunId -or
        $stageReport.TestAssetSet -ne $AssetSet -or
        -not [bool]$stageReport.IsolationVerified -or
        [bool]$stageReport.ExecutedGameOrModCode -or
        -not [string]::Equals($destination, $expectedDestination, [StringComparison]::OrdinalIgnoreCase)) {
        throw "The recorded stage report for '$AssetSet' is not a matching isolated PASS."
    }

    $manifestPath = Join-Path (Split-Path -Parent $reportPath) 'asset-manifest.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf) -or
        (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256 -ErrorAction Stop).Hash -ne
        [string]$stageReport.ManifestSHA256) {
        throw "The staged asset manifest for '$AssetSet' is missing or changed."
    }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -ErrorAction Stop | ConvertFrom-Json
    if ($manifest.FormatVersion -ne 1 -or
        $manifest.TestAssetSet -ne $AssetSet -or
        @($manifest.Files).Count -ne [int]$stageReport.FilesVerified -or
        [long]$manifest.TotalBytes -ne [long]$stageReport.TotalBytes) {
        throw "The staged asset manifest metadata for '$AssetSet' does not match its verified report."
    }
    return $stageReport
}

function Assert-ApprovedOfflineSuiteRun {
    param([Parameter(Mandatory = $true)][string]$RunId)

    if ($RunId -notmatch '^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$') {
        throw 'Invalid offline-suite RunId.'
    }
    $relativeReport = Join-Path (Join-Path (Join-Path 'artifacts\testlab' $RunId) 'collected') 'host-report.json'
    $reportPath = Resolve-ApprovedPath -RelativePath $relativeReport -AllowedRoot $testLabArtifactsRoot -PathType Leaf
    if ((Get-Item -LiteralPath $reportPath -Force -ErrorAction Stop).Length -gt 4MB) {
        throw 'The offline-suite host report exceeds the 4 MiB read limit.'
    }
    $report = Get-Content -LiteralPath $reportPath -Raw -ErrorAction Stop | ConvertFrom-Json
    if ($report.Operation -ne 'StartOfflineSuite' -or
        $report.RunId -ne $RunId -or
        -not [bool]$report.IsolationVerified -or
        [bool]$report.ExecutedGameOrModCode) {
        throw 'The target RunId is not a recorded isolated offline-suite run.'
    }
    return [pscustomobject]@{
        Report = $report
        HostReportPath = $reportPath
        CollectedPath = Split-Path -Parent $reportPath
    }
}

function Get-OfflineSuiteGuestStatus {
    param(
        [Parameter(Mandatory = $true)][string]$RunId,
        [Parameter()][int]$ExpectedProcessId = 0
    )

    $guestRunRoot = "C:\RelayTestLab\Runs\$RunId"
    return Invoke-Command -Session $Session -ArgumentList $guestRunRoot, $RunId, $ExpectedProcessId -ErrorAction Stop -ScriptBlock {
        param($runRoot, $expectedRunId, $expectedProcessId)
        $ErrorActionPreference = 'Stop'
        Set-StrictMode -Version Latest
        if (-not (Test-Path -LiteralPath $runRoot -PathType Container)) {
            return [pscustomobject]@{
                RunId = $expectedRunId
                Result = 'NOT_STARTED'
                CurrentStep = $null
                CompletedSteps = 0
                ProcessId = $null
                ProcessRunning = $false
                UpdatedUtc = $null
                HasReport = $false
            }
        }
        $runItem = Get-Item -LiteralPath $runRoot -Force
        if ($runItem.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'The guest run directory is a reparse point.'
        }
        $reportsRoot = Join-Path $runRoot 'reports'
        if (-not (Test-Path -LiteralPath $reportsRoot -PathType Container)) {
            return [pscustomobject]@{
                RunId = $expectedRunId
                Result = 'NOT_STARTED'
                CurrentStep = $null
                CompletedSteps = 0
                ProcessId = $null
                ProcessRunning = $false
                UpdatedUtc = $null
                HasReport = $false
            }
        }
        if ((Get-Item -LiteralPath $reportsRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'The fixed guest reports directory is a reparse point.'
        }
        $statusPath = Join-Path $reportsRoot 'offline-suite-status.json'
        $reportPath = Join-Path $reportsRoot 'offline-suite-report.json'
        $status = $null
        $report = $null
        if (Test-Path -LiteralPath $statusPath -PathType Leaf) {
            $statusItem = Get-Item -LiteralPath $statusPath -Force
            if ($statusItem.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw 'Guest status file is a reparse point.'
            }
            if ($statusItem.Length -gt 1MB) {
                throw 'Guest status file exceeds the 1 MiB read limit.'
            }
            $status = Get-Content -LiteralPath $statusPath -Raw -ErrorAction Stop | ConvertFrom-Json
            if ($status.RunId -ne $expectedRunId) {
                throw 'Guest status RunId does not match the requested run.'
            }
        }
        if (Test-Path -LiteralPath $reportPath -PathType Leaf) {
            $reportItem = Get-Item -LiteralPath $reportPath -Force
            if ($reportItem.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw 'Guest report file is a reparse point.'
            }
            if ($reportItem.Length -gt 4MB) {
                throw 'Guest scenario report exceeds the 4 MiB read limit.'
            }
            $report = Get-Content -LiteralPath $reportPath -Raw -ErrorAction Stop | ConvertFrom-Json
            if ($report.RunId -ne $expectedRunId -or $report.Suite -ne 'Offline16_4') {
                throw 'Guest scenario report identity is invalid.'
            }
        }

        $processRunning = $false
        $processId = if ($status -and [int]$status.ProcessId -gt 0) {
            [int]$status.ProcessId
        }
        else {
            [int]$expectedProcessId
        }
        if ($processId -gt 0) {
            $process = Get-CimInstance -ClassName Win32_Process `
                -Filter "ProcessId=$processId" -ErrorAction Stop
            if ($process) {
                $expectedExecutable = Join-Path (Join-Path $runRoot 'scenario-runner') 'TestLabScenarioRunner.exe'
                if (-not [string]::Equals(
                    [string]$process.ExecutablePath,
                    $expectedExecutable,
                    [StringComparison]::OrdinalIgnoreCase)) {
                    throw 'Run status PID does not identify the fixed scenario-runner executable.'
                }
                $processRunning = $true
            }
        }

        $result = if ($report) { [string]$report.Result }
            elseif ($status) { [string]$status.Result }
            elseif ($processRunning) { 'RUNNING' }
            else { 'NOT_STARTED' }
        if (-not $report -and $status -and
            $status.Result -in @('RUNNING', 'CANCEL_REQUESTED') -and -not $processRunning) {
            $result = 'INTERRUPTED'
        }
        [pscustomobject]@{
            RunId = $expectedRunId
            Result = $result
            CurrentStep = if ($status) { [string]$status.CurrentStep } else { $null }
            CompletedSteps = if ($status) { [int]$status.CompletedSteps } else { 0 }
            ProcessId = if ($processId -gt 0) { $processId } else { $null }
            ProcessRunning = $processRunning
            UpdatedUtc = if ($status) { [string]$status.UpdatedUtc } else { $null }
            HasReport = ($null -ne $report)
        }
    }
}

function Invoke-RelayLifecycle {
    param(
        [Parameter(Mandatory = $true)][string]$RunId,
        [Parameter(Mandatory = $true)][ValidateSet('Start', 'Status', 'Stop', 'Restart')][string]$Action
    )

    $approved = Assert-ApprovedOfflineSuiteRun -RunId $RunId
    if ($approved.Report.Result -ne 'PASS' -or
        [string]$approved.Report.RunnerManifestSHA256 -notmatch '^[0-9A-Fa-f]{64}$') {
        throw 'Relay requires a completed, verified runner publish.'
    }
    if (-not $RunnerSession -or $RunnerSession.State -ne 'Opened' -or -not $runnerIdentity) {
        throw 'A verified non-administrator RelayTestRunner session is required.'
    }
    if ($Action -in @('Start', 'Restart')) {
        if ($UseCurrentTestBaseline -or -not $ConfirmCleanCheckpointApplied) {
            throw 'Relay launch requires an actually restored and operator-confirmed clean baseline.'
        }
        Assert-ApprovedTestLabSource
        $observation = & $testLabScript -Session $Session -RepositoryRoot $repositoryRoot -InspectBaseline `
            -DeferHostSQLiteVerification -ConfirmCleanCheckpointApplied `
            -ConfirmNoHostDriveRedirection -ConfirmOnlyDisposableGuestDisks
        if ($observation.Result -ne 'PASS' -or $observation.Scope -ne 'CurrentIsolationAndDefenderOnly') {
            throw 'Current VM isolation and Defender checks failed.'
        }
    }

    $expectedManifestHash = [string]$approved.Report.RunnerManifestSHA256
    $expectedSid = [string]$runnerIdentity.Sid
    return Invoke-Command -Session $RunnerSession -ArgumentList $RunId, $Action, $expectedManifestHash, $expectedSid -ErrorAction Stop -ScriptBlock {
        param($id, $action, $expectedHash, $expectedSid)
        $ErrorActionPreference = 'Stop'
        Set-StrictMode -Version Latest
        if ($id -notmatch '^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$' -or
            $action -notin @('Start', 'Status', 'Stop', 'Restart')) {
            throw 'Invalid Relay lifecycle request.'
        }
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        $adminSid = 'S-1-5-32-544'
        if ($identity.User.Value -ne $expectedSid -or
            $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or
            @($identity.Groups | Where-Object { $_.Value -eq $adminSid }).Count -gt 0) {
            throw 'Relay lifecycle requires the verified non-administrator runner identity.'
        }
        Add-Type -AssemblyName System.DirectoryServices.AccountManagement -ErrorAction Stop
        $context = [System.DirectoryServices.AccountManagement.PrincipalContext]::new(
            [System.DirectoryServices.AccountManagement.ContextType]::Machine)
        $account = $null
        $groups = $null
        try {
            $account = [System.DirectoryServices.AccountManagement.UserPrincipal]::FindByIdentity(
                $context, [System.DirectoryServices.AccountManagement.IdentityType]::Sid, $identity.User.Value)
            if (-not $account -or $account.SamAccountName -ne 'RelayTestRunner') {
                throw 'Relay lifecycle requires the local RelayTestRunner account.'
            }
            $groups = $account.GetAuthorizationGroups()
            if (@($groups | Where-Object { $_.Sid -and $_.Sid.Value -eq $adminSid }).Count -gt 0) {
                throw 'RelayTestRunner cannot belong to Administrators.'
            }
        }
        finally {
            if ($groups) { $groups.Dispose() }
            if ($account) { $account.Dispose() }
            $context.Dispose()
        }
        $root = Join-Path 'C:\RelayTestLab\Runs' $id
        $payload = Join-Path $root 'scenario-runner'
        $control = Join-Path $root 'relay-ui'
        $ownerPath = Join-Path $control '_relay-ui-owner.json'
        $statusPath = Join-Path $control 'status.json'
        $closePath = Join-Path $control 'close.request'
        $taskName = "RelayTestLab-UI-$id"
        $app = Join-Path $payload 'Relay.App.exe'
        foreach ($path in @('C:\RelayTestLab', 'C:\RelayTestLab\Runs', $root, $payload)) {
            if (-not (Test-Path -LiteralPath $path -PathType Container) -or
                ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "Missing or unsafe Relay lifecycle directory: '$path'."
            }
        }
        if (Test-Path -LiteralPath $control) {
            if (-not (Test-Path -LiteralPath $control -PathType Container) -or
                ((Get-Item -LiteralPath $control -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                -not (Test-Path -LiteralPath $ownerPath -PathType Leaf)) {
                throw 'Relay control directory is unsafe or its ownership is unknown.'
            }
            $ownerFile = Get-Item -LiteralPath $ownerPath -Force
            if (($ownerFile.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $ownerFile.Length -gt 4096) {
                throw 'Relay control ownership metadata is unsafe.'
            }
            $owner = Get-Content -LiteralPath $ownerPath -Raw -ErrorAction Stop | ConvertFrom-Json
            if ($owner.FormatVersion -ne 1 -or $owner.RunId -ne $id) {
                throw 'Relay control ownership metadata does not match the run.'
            }
        }

        function Read-RelayStatus {
            if (-not (Test-Path -LiteralPath $statusPath -PathType Leaf)) {
                return [pscustomobject]@{ RunId = $id; State = 'NOT_STARTED'; ProcessId = $null; UiVerified = $false }
            }
            $file = Get-Item -LiteralPath $statusPath -Force
            if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -gt 65536) {
                throw 'Relay status file is unsafe or oversized.'
            }
            $status = Get-Content -LiteralPath $statusPath -Raw -ErrorAction Stop | ConvertFrom-Json
            if ($status.RunId -ne $id -or $status.State -notin @('STARTING', 'RUNNING', 'STOPPED', 'FAILED')) {
                throw 'Relay status identity or state is invalid.'
            }
            if ($status.State -eq 'RUNNING') {
                $pidValue = [int]$status.ProcessId
                $process = Get-Process -Id $pidValue -ErrorAction SilentlyContinue
                $cim = Get-CimInstance -ClassName Win32_Process -Filter "ProcessId=$pidValue" -ErrorAction Stop
                if (-not $process -or -not $cim -or
                    -not [string]::Equals([string]$cim.ExecutablePath, $app, [StringComparison]::OrdinalIgnoreCase) -or
                    $process.StartTime.ToUniversalTime().Ticks -ne [long]$status.StartTicks -or
                    [DateTimeOffset]::Parse([string]$status.ObservedUtc).UtcDateTime -lt [DateTime]::UtcNow.AddSeconds(-15)) {
                    $status.State = 'INTERRUPTED'
                    $status.UiVerified = $false
                }
            }
            return $status
        }

        function Stop-RelayInstance {
            $status = Read-RelayStatus
            if ($status.State -eq 'STOPPED' -or $status.State -eq 'NOT_STARTED') { return $status }
            if ($status.State -ne 'RUNNING') {
                throw "Relay cannot be stopped safely in state '$($status.State)'."
            }
            $closeStream = [IO.File]::Open($closePath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try {
                $closeBytes = [Text.Encoding]::ASCII.GetBytes('close')
                $closeStream.Write($closeBytes, 0, $closeBytes.Length)
            }
            finally { $closeStream.Dispose() }
            $deadline = [DateTime]::UtcNow.AddSeconds(35)
            do {
                Start-Sleep -Milliseconds 500
                $status = Read-RelayStatus
                if ($status.State -eq 'STOPPED') { return $status }
                if ($status.State -eq 'FAILED') {
                    throw "Relay did not confirm a graceful exit: $($status.State)."
                }
            } while ([DateTime]::UtcNow -lt $deadline)
            throw 'Relay did not confirm a graceful exit within 35 seconds.'
        }

        if ($action -eq 'Status') { return Read-RelayStatus }
        if ($action -eq 'Stop') { return Stop-RelayInstance }
        if ($action -eq 'Restart') {
            $null = Stop-RelayInstance
        }
        $current = Read-RelayStatus
        if ($current.State -notin @('NOT_STARTED', 'STOPPED')) {
            throw "Relay cannot be started in state '$($current.State)'."
        }
        $interactiveUser = (Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop).UserName
        if (-not [string]::Equals($interactiveUser, $identity.Name, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'RelayTestRunner must already be logged into the interactive guest desktop.'
        }
        $manifestPath = Join-Path $payload '_scenario-runner-manifest.json'
        if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf) -or
            ((Get-Item -LiteralPath $manifestPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-Item -LiteralPath $manifestPath).Length -gt 4MB -or
            (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash -ne $expectedHash) {
            throw 'The staged runner manifest is missing, unsafe or changed.'
        }
        $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        $expected = @{}
        foreach ($entry in @($manifest.Files)) {
            $relative = [string]$entry.Path
            if ([IO.Path]::IsPathRooted($relative) -or $relative -match '(^|[\\/])\.\.([\\/]|$)' -or
                $relative.Contains(':')) { throw 'Unsafe runner manifest path.' }
            $path = [IO.Path]::GetFullPath((Join-Path $payload $relative))
            if (-not $path.StartsWith(([IO.Path]::GetFullPath($payload).TrimEnd('\') + '\'), [StringComparison]::OrdinalIgnoreCase) -or
                $expected.ContainsKey($path) -or -not (Test-Path -LiteralPath $path -PathType Leaf)) {
                throw 'Runner manifest contains a duplicate, missing or escaping file.'
            }
            $file = Get-Item -LiteralPath $path -Force
            if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                $file.Length -ne [long]$entry.Length -or
                (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne [string]$entry.SHA256) {
                throw "Runner file verification failed: '$relative'."
            }
            $expected[$path] = $true
        }
        $items = @(Get-ChildItem -LiteralPath $payload -Recurse -Force)
        if (@($items | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count -gt 0 -or
            @($items | Where-Object { -not $_.PSIsContainer -and $_.FullName -ne $manifestPath }).Count -ne $expected.Count -or
            -not $expected.ContainsKey($app)) {
            throw 'Runner publish contains unexpected files or reparse points.'
        }
        if (-not (Test-Path -LiteralPath $control)) {
            $null = New-Item -ItemType Directory -Path $control -ErrorAction Stop
            $owner = [pscustomobject]@{ FormatVersion = 1; RunId = $id } | ConvertTo-Json -Compress
            $ownerStream = [IO.File]::Open($ownerPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try {
                $ownerBytes = [Text.Encoding]::UTF8.GetBytes($owner)
                $ownerStream.Write($ownerBytes, 0, $ownerBytes.Length)
            }
            finally { $ownerStream.Dispose() }
        }
        foreach ($path in @($statusPath, $closePath, (Join-Path $control 'data'))) {
            if ((Test-Path -LiteralPath $path) -and
                ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Relay control paths cannot be reparse points.'
            }
        }
        $existingTask = Get-ScheduledTask -ErrorAction Stop |
            Where-Object { $_.TaskName -eq $taskName -and $_.TaskPath -eq '\' }
        if ($existingTask -and $current.State -eq 'STOPPED') {
            $deadline = [DateTime]::UtcNow.AddSeconds(5)
            do {
                Start-Sleep -Milliseconds 250
                $existingTask = Get-ScheduledTask -ErrorAction Stop |
                    Where-Object { $_.TaskName -eq $taskName -and $_.TaskPath -eq '\' }
            } while ($existingTask -and [DateTime]::UtcNow -lt $deadline)
        }
        if ($existingTask) {
            throw 'A prior Relay task exists; refusing to replace an unverified task.'
        }
        if (Test-Path -LiteralPath $closePath) { Remove-Item -LiteralPath $closePath -ErrorAction Stop }
        if (Test-Path -LiteralPath $statusPath) { Remove-Item -LiteralPath $statusPath -ErrorAction Stop }
        $worker = @'
$ErrorActionPreference = 'Stop'
$id = '__RUN_ID__'
$expectedManifestHash = '__MANIFEST_HASH__'
$control = "C:\RelayTestLab\Runs\$id\relay-ui"
$payload = "C:\RelayTestLab\Runs\$id\scenario-runner"
$app = Join-Path $payload 'Relay.App.exe'
$statusPath = Join-Path $control 'status.json'
$closePath = Join-Path $control 'close.request'
$taskName = "RelayTestLab-UI-$id"
$env:RELAY_TEST_DATA_ROOT = Join-Path $control 'data'
$process = $null
$startTicks = 0
$locks = [Collections.Generic.List[IO.FileStream]]::new()
function Write-RelayStatus($state, $ui, $detail) {
    $value = [pscustomobject]@{
        RunId = $id; State = $state
        ProcessId = if ($process) { $process.Id } else { $null }
        StartTicks = $startTicks
        UiVerified = $ui; Detail = $detail; ObservedUtc = [DateTime]::UtcNow.ToString('o')
    }
    $temporary = "$statusPath.$([Guid]::NewGuid().ToString('N')).tmp"
    $stream = [IO.File]::Open($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes(($value | ConvertTo-Json -Compress))
        $stream.Write($bytes, 0, $bytes.Length)
    }
    finally { $stream.Dispose() }
    try { Move-Item -LiteralPath $temporary -Destination $statusPath -Force }
    finally {
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -ErrorAction Stop }
    }
}
try {
    Write-RelayStatus 'STARTING' $false $null
    $manifestPath = Join-Path $payload '_scenario-runner-manifest.json'
    $manifestStream = [IO.File]::Open($manifestPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $locks.Add($manifestStream)
    if ($manifestStream.Length -gt 4MB) { throw 'Runner manifest exceeds the size limit.' }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $actual = [BitConverter]::ToString($sha.ComputeHash($manifestStream)).Replace('-', '') }
    finally { $sha.Dispose() }
    if ($actual -ne $expectedManifestHash) { throw 'Runner manifest changed before launch.' }
    $manifestStream.Position = 0
    $reader = [IO.StreamReader]::new($manifestStream, [Text.Encoding]::UTF8, $true, 1024, $true)
    try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json }
    finally { $reader.Dispose() }
    foreach ($entry in @($manifest.Files)) {
        $relative = [string]$entry.Path
        if ([IO.Path]::IsPathRooted($relative) -or $relative -match '(^|[\\/])\.\.([\\/]|$)' -or
            $relative.Contains(':')) { throw 'Unsafe runner manifest path.' }
        $path = [IO.Path]::GetFullPath((Join-Path $payload $relative))
        if (-not $path.StartsWith(([IO.Path]::GetFullPath($payload).TrimEnd('\') + '\'), [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Runner manifest path escaped the payload.'
        }
        $item = Get-Item -LiteralPath $path -Force -ErrorAction Stop
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Runner file is a reparse point.' }
        $stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        $locks.Add($stream)
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $actual = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
        finally { $sha.Dispose() }
        if ($stream.Length -ne [long]$entry.Length -or $actual -ne [string]$entry.SHA256) {
            throw "Runner file changed before launch: '$relative'."
        }
    }
    $process = Start-Process -FilePath $app -WorkingDirectory (Split-Path -Parent $app) -PassThru
    $startTicks = $process.StartTime.ToUniversalTime().Ticks
    $deadline = [DateTime]::UtcNow.AddSeconds(75)
    while ([DateTime]::UtcNow -lt $deadline -and -not $process.HasExited) {
        $process.Refresh()
        if ($process.MainWindowHandle -ne [IntPtr]::Zero -and $process.MainWindowTitle -match 'Relay' -and
            (Test-Path -LiteralPath (Join-Path $env:RELAY_TEST_DATA_ROOT 'relay.db') -PathType Leaf)) { break }
        Start-Sleep -Milliseconds 500
    }
    if ($process.HasExited -or $process.MainWindowHandle -eq [IntPtr]::Zero -or
        $process.MainWindowTitle -notmatch 'Relay' -or
        -not (Test-Path -LiteralPath (Join-Path $env:RELAY_TEST_DATA_ROOT 'relay.db') -PathType Leaf)) {
        throw 'Relay did not create its visible window and isolated database.'
    }
    while (-not $process.HasExited) {
        $process.Refresh()
        $visible = $process.MainWindowHandle -ne [IntPtr]::Zero -and $process.MainWindowTitle -match 'Relay' -and
            (Test-Path -LiteralPath (Join-Path $env:RELAY_TEST_DATA_ROOT 'relay.db') -PathType Leaf)
        Write-RelayStatus 'RUNNING' $visible $null
        if (Test-Path -LiteralPath $closePath -PathType Leaf) {
            if (-not $process.CloseMainWindow()) { throw 'Relay did not accept the close request.' }
            if (-not $process.WaitForExit(30000)) { throw 'Relay did not exit after the close request.' }
            break
        }
        Start-Sleep -Seconds 1
    }
    if ($process.ExitCode -ne 0) { throw "Relay exited with code $($process.ExitCode)." }
    Write-RelayStatus 'STOPPED' $false "ExitCode=$($process.ExitCode)"
}
catch {
    $failure = $_.Exception.ToString()
    if ($process -and -not $process.HasExited) {
        $null = $process.CloseMainWindow()
        $null = $process.WaitForExit(15000)
    }
    Write-RelayStatus 'FAILED' $false $failure
    throw
}
finally {
    try {
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction Stop
    }
    catch {
        Write-RelayStatus 'FAILED' $false ("Could not remove Relay task: " + $_.Exception.ToString())
        throw
    }
    finally {
        foreach ($stream in $locks) { $stream.Dispose() }
    }
}
'@
        $worker = $worker.Replace('__RUN_ID__', $id).Replace('__MANIFEST_HASH__', $expectedHash)
        $encodedWorker = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($worker))
        $actionDefinition = New-ScheduledTaskAction -Execute (Join-Path $PSHOME 'powershell.exe') `
            -Argument ('-NoProfile -EncodedCommand ' + $encodedWorker)
        $taskPrincipal = New-ScheduledTaskPrincipal -UserId $identity.Name -LogonType Interactive -RunLevel Limited
        $taskSettings = New-ScheduledTaskSettingsSet -StartWhenAvailable
        $null = Register-ScheduledTask -TaskName $taskName -Action $actionDefinition -Principal $taskPrincipal -Settings $taskSettings -ErrorAction Stop
        try {
            Start-ScheduledTask -TaskName $taskName -ErrorAction Stop
        }
        catch {
            Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction Stop
            throw
        }
        $deadline = [DateTime]::UtcNow.AddSeconds(80)
        do {
            Start-Sleep -Milliseconds 500
            $status = Read-RelayStatus
            if ($status.State -eq 'RUNNING' -and $status.UiVerified) { return $status }
            if ($status.State -in @('FAILED', 'INTERRUPTED', 'STOPPED')) {
                throw "Relay launch failed: $($status.State). $($status.Detail)"
            }
        } while ([DateTime]::UtcNow -lt $deadline)
        throw 'Timed out waiting for Relay; inspect its status before retrying.'
    }
}

function Assert-BridgeSessionsAlive {
    try {
        if ($Session.State -ne 'Opened' -or
            ($RunnerSession -and $RunnerSession.State -ne 'Opened')) {
            throw 'A PowerShell Direct session is not open.'
        }
        $null = Invoke-Command -Session $Session -ErrorAction Stop -ScriptBlock { $true }
        if ($RunnerSession -and $RunnerSession.InstanceId -ne $Session.InstanceId) {
            $null = Invoke-Command -Session $RunnerSession -ErrorAction Stop -ScriptBlock { $true }
        }
    }
    catch {
        throw [InvalidOperationException]::new('RelayTestLabSessionUnavailable: PowerShell Direct heartbeat failed.', $_.Exception)
    }
}

function Read-BridgeRequestLine {
    param(
        [Parameter(Mandatory = $true)][IO.Stream]$Stream,
        [int]$TimeoutMilliseconds = 15000
    )
    $buffer = New-Object byte[] 1024
    $bytes = [IO.MemoryStream]::new()
    $timer = [Diagnostics.Stopwatch]::StartNew()
    try {
        while ($true) {
            $remaining = $TimeoutMilliseconds - $timer.ElapsedMilliseconds
            if ($remaining -le 0) { throw 'Bridge request timed out.' }
            $read = $Stream.ReadAsync($buffer, 0, $buffer.Length)
            if (-not $read.Wait([int]$remaining)) { throw 'Bridge request timed out.' }
            $count = $read.Result
            if ($count -eq 0) { throw 'Bridge request ended before its newline.' }
            $newline = [Array]::IndexOf($buffer, [byte]10, 0, $count)
            $length = if ($newline -ge 0) { $newline } else { $count }
            if ($bytes.Length + $length -gt 65536) { throw 'Bridge request exceeds 16 KB.' }
            $bytes.Write($buffer, 0, $length)
            if ($newline -ge 0) {
                $line = [Text.UTF8Encoding]::new($false, $true).GetString($bytes.ToArray())
                if ($line.Length -gt 0 -and $line[0] -eq [char]0xFEFF) { $line = $line.Substring(1) }
                $line = $line.TrimEnd("`r")
                if ([string]::IsNullOrWhiteSpace($line) -or $line.Length -gt 16384) {
                    throw 'Bridge request is empty or exceeds 16 KB.'
                }
                return $line
            }
        }
    }
    finally {
        $bytes.Dispose()
    }
}

function Get-BridgePinnedVm {
    $vm = Get-VM -Id $PinnedVmId -ErrorAction Stop
    if ($vm.Id -ne $PinnedVmId -or $vm.Name -cne 'RELAY TEST LAB') {
        throw [Security.SecurityException]::new('The pinned Test Lab VM identity changed.')
    }
    $adapters = @(Get-VMNetworkAdapter -VM $vm -ErrorAction Stop)
    if (@($adapters | Where-Object { -not [string]::IsNullOrWhiteSpace($_.SwitchName) }).Count -ne 0) {
        throw [Security.SecurityException]::new('The Test Lab VM has a connected network adapter.')
    }
    $drives = @(Get-VMHardDiskDrive -VM $vm -ErrorAction Stop)
    if ($drives.Count -eq 0) {
        throw [Security.SecurityException]::new('The Test Lab VM has no disposable virtual disk.')
    }
    foreach ($drive in $drives) {
        if ([string]::IsNullOrWhiteSpace($drive.Path) -or
            $drive.Path -match '^(?i)\\\\\.\\PhysicalDrive' -or
            [IO.Path]::GetExtension($drive.Path) -ieq '.vhds') {
            throw [Security.SecurityException]::new('The Test Lab VM references a physical or shared disk.')
        }
    }
    if (@(Get-VMDvdDrive -VM $vm -ErrorAction Stop |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_.Path) }).Count -gt 0) {
        throw [Security.SecurityException]::new('The Test Lab VM has host-backed DVD/ISO media attached.')
    }
    return $vm
}

function Assert-NoActiveGuestOperation {
    if (-not $RunnerSession -or $RunnerSession.State -ne 'Opened') {
        throw 'A live non-administrator runner session is required before changing VM power state.'
    }
    $activeProcesses = Invoke-Command -Session $RunnerSession -ErrorAction Stop -ScriptBlock {
        @(Get-Process -Name 'TestLabScenarioRunner', 'Relay.App' -ErrorAction SilentlyContinue |
            Select-Object -ExpandProperty ProcessName -Unique)
    }
    if (@($activeProcesses | Where-Object { $_ -in @('TestLabScenarioRunner', 'Relay.App') }).Count -gt 0) {
        throw 'A test runner or RELAY instance is active; VM power changes are blocked.'
    }
}

function Assert-CheckpointRestoreUnavailable {
    throw 'Checkpoint restoration is disabled because no trusted checkpoint verifier has produced authenticated evidence.'
}

function Invoke-BridgeVmLifecycle {
    param([ValidateSet('Start', 'Stop', 'Restart', 'RestoreVerifiedCheckpoint')][string]$Action)
    if ($Action -eq 'RestoreVerifiedCheckpoint') {
        Assert-CheckpointRestoreUnavailable
    }
    $vm = Get-BridgePinnedVm
    $stopTargetState = if ($vm.State -eq 'Off') { 'Off' } else { 'Saved' }
    if ($Action -eq 'Start') {
        if ($vm.State -eq 'Off' -or $vm.State -eq 'Saved') {
            Start-VM -VM $vm -ErrorAction Stop | Out-Null
        }
        elseif ($vm.State -eq 'Paused') {
            Resume-VM -VM $vm -ErrorAction Stop | Out-Null
        }
    }
    elseif ($Action -eq 'Stop') {
        if ($vm.State -eq 'Running') {
            Assert-NoActiveGuestOperation
            Stop-VM -VM $vm -Save -Confirm:$false -ErrorAction Stop
        }
        elseif ($vm.State -eq 'Paused') {
            Stop-VM -VM $vm -Save -Confirm:$false -ErrorAction Stop
        }
    }
    elseif ($Action -eq 'Restart') {
        if ($vm.State -eq 'Running' -or $vm.State -eq 'Paused') {
            Assert-NoActiveGuestOperation
            Stop-VM -VM $vm -Save -Confirm:$false -ErrorAction Stop
        }
        $vm = Get-VM -Id $PinnedVmId -ErrorAction Stop
        if ($vm.State -notin @('Off', 'Saved')) {
            throw "VM restart stopped in an unexpected state '$($vm.State)'."
        }
        Start-VM -VM $vm -ErrorAction Stop | Out-Null
    }

    $deadline = [DateTime]::UtcNow.AddMinutes(5)
    $expectedState = if ($Action -eq 'Stop') { $stopTargetState } else { 'Running' }
    do {
        Start-Sleep -Seconds 2
        $vm = Get-BridgePinnedVm
    } while ([string]$vm.State -ne $expectedState -and [DateTime]::UtcNow -lt $deadline)
    if ([string]$vm.State -ne $expectedState) {
        throw "VM $Action did not reach expected state '$expectedState' within five minutes (current '$($vm.State)')."
    }
    return [pscustomobject]@{
        Action = $Action
        VmId = [string]$vm.Id
        VmName = $vm.Name
        State = [string]$vm.State
        CheckpointRestored = $false
    }
}

function Invoke-BridgeRequest {
    param([Parameter(Mandatory = $true)]$Request)

    $properties = @($Request.PSObject.Properties.Name)
    $operation = [string]$Request.Operation
    if ($operation -eq 'VmLifecycle') {
        if (@($properties | Where-Object { $_ -notin @('Operation', 'Action') }).Count -gt 0 -or
            -not $Request.PSObject.Properties['Action'] -or
            $Request.Action -isnot [string] -or
            $Request.Action -notin @('Start', 'Stop', 'Restart', 'RestoreVerifiedCheckpoint')) {
            throw 'VmLifecycle accepts only a fixed Action value.'
        }
        $vmResult = Invoke-BridgeVmLifecycle -Action ([string]$Request.Action)
        return [pscustomobject]@{
            Success = $true
            Operation = 'VmLifecycle'
            Status = $vmResult
        }
    }
    if ($operation -eq 'Status') {
        if (@($properties | Where-Object { $_ -ne 'Operation' }).Count -gt 0) {
            throw 'Status requests cannot include additional fields.'
        }
        return [pscustomobject]@{
            Success = $true
            Operation = 'Status'
            SessionState = [string]$Session.State
            SessionHealthChecks = 'BeforeRequestAndIdle'
            VmId = [string]$PinnedVmId
            VmState = [string](Get-VM -Id $PinnedVmId -ErrorAction Stop).State
            GuestName = $guestName
            CheckpointName = 'RELAY LAB READY'
            CheckpointId = $checkpointId
            CheckpointExists = $true
            CheckpointRestored = $false
            VerifiedCheckpointAvailable = $false
            CheckpointRestoreBlockReason = 'No trusted checkpoint verifier is configured.'
            CleanBaseline = if ($ConfirmCleanCheckpointApplied) { 'OperatorConfirmedNotIndependentlyVerified' } else { 'Unknown' }
            BaselineObservation = $baselineObservation
            RunnerSessionState = if ($RunnerSession) { [string]$RunnerSession.State } else { 'NotConfigured' }
            GuestRunnerIdentity = $runnerIdentity
            TestLabScriptSHA256 = $testLabHash
        }
    }
    if ($operation -eq 'LaunchRelay') {
        if (@($properties | Where-Object { $_ -notin @('Operation', 'Action', 'RunId') }).Count -gt 0 -or
            -not $Request.PSObject.Properties['Action'] -or -not $Request.PSObject.Properties['RunId'] -or
            $Request.Action -isnot [string] -or $Request.RunId -isnot [string] -or
            $Request.Action -notin @('Start', 'Status', 'Stop', 'Restart') -or
            $Request.RunId -notmatch '^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$') {
            throw 'LaunchRelay requires only a valid Action and RunId.'
        }
        $result = Invoke-RelayLifecycle -RunId $Request.RunId -Action $Request.Action
        return [pscustomobject]@{ Success = $true; Operation = 'LaunchRelay'; Action = $Request.Action; Status = $result }
    }
    if ($operation -eq 'StageAssets') {
        if (@($properties | Where-Object { $_ -notin @('Operation', 'TestAssetSet') }).Count -gt 0 -or
            -not $Request.PSObject.Properties['TestAssetSet']) {
            throw 'StageAssets accepts only the fixed TestAssetSet field.'
        }
        $assetSet = [string]$Request.TestAssetSet
        if ($assetSet -notin @('COTL', 'SHIELD', 'WALKI', 'UPDATES')) {
            throw "Unsupported test asset set '$assetSet'."
        }
        $null = Resolve-ApprovedPath -RelativePath ("artifacts\testlab-inputs\$assetSet") -AllowedRoot $testLabInputsRoot -PathType Container
        Assert-ApprovedTestLabSource

        $parameters = @{
            Session = $Session
            TestAssetSet = $assetSet
            StageTestAssets = $true
            RepositoryRoot = $repositoryRoot
            DeferHostSQLiteVerification = $true
            ConfirmNoHostDriveRedirection = $true
            ConfirmOnlyDisposableGuestDisks = $true
        }
        if ($UseCurrentTestBaseline) { $parameters.UseCurrentTestBaseline = $true }
        else { $parameters.ConfirmCleanCheckpointApplied = $true }
        try {
            $stageReport = & $testLabScript @parameters
            return [pscustomobject]@{
                Success = $true
                Operation = 'StageAssets'
                RunId = $stageReport.RunId
                Result = $stageReport.Result
                TestAssetSet = $stageReport.TestAssetSet
                GuestDestination = $stageReport.GuestDestination
                FilesVerified = $stageReport.FilesVerified
                TotalBytes = $stageReport.TotalBytes
                ManifestSHA256 = $stageReport.ManifestSHA256
                ReportDirectory = $stageReport.ReportDirectory
                ExecutedGameOrModCode = $stageReport.ExecutedGameOrModCode
            }
        }
        catch {
            $message = $_.Exception.ToString()
            $reportMatch = [regex]::Match($message, 'artifacts\\testlab\\Relay1640-[A-Za-z0-9-]+\\collected')
            return [pscustomobject]@{
                Success = $false
                Operation = 'StageAssets'
                Error = $message
                ReportDirectory = if ($reportMatch.Success) { $reportMatch.Value } else { $null }
            }
        }
    }
    if ($operation -eq 'StartOfflineSuite') {
        $allowedSuiteProperties = @('Operation', 'RunId', 'ShieldAssetRunId', 'WalkiAssetRunId', 'UpdatesAssetRunId')
        if (@($properties | Where-Object { $_ -notin $allowedSuiteProperties }).Count -gt 0) {
            throw 'StartOfflineSuite accepts only its RunId and three staged asset run IDs.'
        }
        foreach ($requiredProperty in @('RunId', 'ShieldAssetRunId', 'WalkiAssetRunId', 'UpdatesAssetRunId')) {
            if (-not $Request.PSObject.Properties[$requiredProperty] -or
                $Request.$requiredProperty -isnot [string]) {
                throw "StartOfflineSuite requires string property '$requiredProperty'."
            }
        }
        $requestedRunId = [string]$Request.RunId
        if ($requestedRunId -notmatch '^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$') {
            throw 'StartOfflineSuite RunId is invalid.'
        }
        $existingHostReport = Join-Path (Join-Path (Join-Path $testLabArtifactsRoot $requestedRunId) 'collected') 'host-report.json'
        if (Test-Path -LiteralPath $existingHostReport -PathType Leaf) {
            $existingRun = Assert-ApprovedOfflineSuiteRun -RunId $requestedRunId
            if ($existingRun.Report.Result -in @('FAIL', 'BLOCKED')) {
                return [pscustomobject]@{
                    Success = $true
                    Operation = 'StartOfflineSuite'
                    RunId = $requestedRunId
                    Result = [string]$existingRun.Report.Result
                    Suite = 'Offline16_4'
                    GuestRunnerPID = $existingRun.Report.GuestRunnerPID
                    GuestRunnerIsRunning = $false
                    AlreadyStarted = $true
                    Error = [string]$existingRun.Report.Failure
                    ReportDirectory = "artifacts\testlab\$requestedRunId\collected"
                    ExecutedGameOrModCode = $false
                    ExecutedRelayTestCode = [bool]$existingRun.Report.ExecutedRelayTestCode
                }
            }
            $existingStatus = Get-OfflineSuiteGuestStatus -RunId $requestedRunId `
                -ExpectedProcessId ([int]$existingRun.Report.GuestRunnerPID)
            return [pscustomobject]@{
                Success = $true
                Operation = 'StartOfflineSuite'
                RunId = $requestedRunId
                Result = $existingStatus.Result
                Suite = 'Offline16_4'
                GuestRunnerPID = $existingStatus.ProcessId
                GuestRunnerIsRunning = $existingStatus.ProcessRunning
                AlreadyStarted = $true
                ReportDirectory = "artifacts\testlab\$requestedRunId\collected"
                ExecutedGameOrModCode = $false
                ExecutedRelayTestCode = $true
            }
        }
        Assert-ApprovedTestLabSource
        try {
            $null = Assert-ApprovedStagedAssetRun -RunId ([string]$Request.ShieldAssetRunId) -AssetSet 'SHIELD'
            $null = Assert-ApprovedStagedAssetRun -RunId ([string]$Request.WalkiAssetRunId) -AssetSet 'WALKI'
            $null = Assert-ApprovedStagedAssetRun -RunId ([string]$Request.UpdatesAssetRunId) -AssetSet 'UPDATES'
            $runnerPath = Resolve-ApprovedPath `
                -RelativePath 'artifacts\testlab\scenario-runner-publish' `
                -AllowedRoot $testLabArtifactsRoot `
                -PathType Container
            $parameters = @{
                Session = $Session
                RunnerSession = $RunnerSession
                RunId = $requestedRunId
                StartOfflineSuite = $true
                ScenarioRunnerPublishPath = $runnerPath
                ShieldAssetRunId = [string]$Request.ShieldAssetRunId
                WalkiAssetRunId = [string]$Request.WalkiAssetRunId
                UpdatesAssetRunId = [string]$Request.UpdatesAssetRunId
                RepositoryRoot = $repositoryRoot
                DeferHostSQLiteVerification = $true
                ConfirmNoHostDriveRedirection = $true
                ConfirmOnlyDisposableGuestDisks = $true
            }
            if ($UseCurrentTestBaseline) { $parameters.UseCurrentTestBaseline = $true }
            else { $parameters.ConfirmCleanCheckpointApplied = $true }
            $suiteReport = & $testLabScript @parameters
            return [pscustomobject]@{
                Success = ($suiteReport.Result -in @('RUNNING', 'PASS', 'FAIL', 'BLOCKED', 'CANCELLED'))
                Operation = 'StartOfflineSuite'
                RunId = $suiteReport.RunId
                Result = $suiteReport.Result
                Suite = $suiteReport.Suite
                GuestRunnerPID = $suiteReport.GuestRunnerPID
                GuestRunnerIsRunning = $suiteReport.GuestRunnerIsRunning
                ScenarioReport = $suiteReport.ScenarioReport
                ReportDirectory = $suiteReport.ReportDirectory
                ExecutedGameOrModCode = $false
                ExecutedRelayTestCode = $true
            }
        }
        catch {
            $message = $_.Exception.ToString()
            $reportMatch = [regex]::Match($message, 'artifacts\\testlab\\Relay1640-[A-Za-z0-9-]+\\collected')
            return [pscustomobject]@{
                Success = $false
                Operation = 'StartOfflineSuite'
                Error = $message
                ReportDirectory = if ($reportMatch.Success) { $reportMatch.Value } else { $null }
            }
        }
    }
    if ($operation -in @('GetRunStatus', 'StopRun', 'CollectRun')) {
        if (@($properties | Where-Object { $_ -notin @('Operation', 'RunId') }).Count -gt 0 -or
            -not $Request.PSObject.Properties['RunId'] -or
            $Request.RunId -isnot [string]) {
            throw "$operation accepts only a validated RunId."
        }
        $runId = [string]$Request.RunId
        $approvedRun = Assert-ApprovedOfflineSuiteRun -RunId $runId

        if ($operation -eq 'GetRunStatus') {
            $status = Get-OfflineSuiteGuestStatus -RunId $runId `
                -ExpectedProcessId ([int]$approvedRun.Report.GuestRunnerPID)
            return [pscustomobject]@{
                Success = $true
                Operation = $operation
                Status = $status
            }
        }

        if ($operation -eq 'StopRun') {
            $status = Get-OfflineSuiteGuestStatus -RunId $runId `
                -ExpectedProcessId ([int]$approvedRun.Report.GuestRunnerPID)
            if ($status.Result -in @('RUNNING', 'CANCEL_REQUESTED', 'INTERRUPTED')) {
                if ($status.Result -eq 'INTERRUPTED') {
                    return [pscustomobject]@{
                        Success = $true
                        Operation = $operation
                        Status = $status
                    }
                }
                $guestRunRoot = "C:\RelayTestLab\Runs\$runId"
                $cancelPath = Join-Path $guestRunRoot 'reports\cancel.request'
                Invoke-Command -Session $Session -ArgumentList $guestRunRoot, $cancelPath -ErrorAction Stop -ScriptBlock {
                    param($runRoot, $path)
                    $ErrorActionPreference = 'Stop'
                    Set-StrictMode -Version Latest
                    if (-not (Test-Path -LiteralPath $runRoot -PathType Container) -or
                        (Get-Item -LiteralPath $runRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                        throw 'Cannot safely request cancellation outside the fixed guest run directory.'
                    }
                    Set-Content -LiteralPath $path -Value ([DateTime]::UtcNow.ToString('o')) -Encoding ASCII -ErrorAction Stop
                } | Out-Null
                $status = Get-OfflineSuiteGuestStatus -RunId $runId `
                    -ExpectedProcessId ([int]$approvedRun.Report.GuestRunnerPID)
                if ($status.Result -eq 'RUNNING') {
                    $status.Result = 'CANCEL_REQUESTED'
                }
            }
            return [pscustomobject]@{
                Success = $true
                Operation = $operation
                Status = $status
            }
        }

        $status = Get-OfflineSuiteGuestStatus -RunId $runId
        if ($status.Result -eq 'NOT_STARTED' -and
            $approvedRun.Report.Result -in @('FAIL', 'BLOCKED')) {
            $status.Result = [string]$approvedRun.Report.Result
        }
        $guestRunRoot = "C:\RelayTestLab\Runs\$runId"
        if ($status.Result -eq 'NOT_STARTED') {
            $collectionReport = [pscustomobject]@{
                RunId = $runId
                Result = $status.Result
                Status = $status
                Files = @()
                CollectedUtc = [DateTime]::UtcNow.ToString('o')
            }
            $collectionReport | ConvertTo-Json -Depth 8 |
                Set-Content -LiteralPath (Join-Path $approvedRun.CollectedPath 'collection-report.json') -Encoding UTF8
            return [pscustomobject]@{
                Success = $true
                Operation = $operation
                RunId = $runId
                Result = $status.Result
                Status = $status
                CollectedFiles = @()
                ReportDirectory = "artifacts\testlab\$runId\collected"
            }
        }
        $guestFiles = Invoke-Command -Session $Session -ArgumentList $guestRunRoot -ErrorAction Stop -ScriptBlock {
            param($runRoot)
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version Latest
            $reportsRoot = Join-Path $runRoot 'reports'
            foreach ($name in @(
                'offline-suite-report.json',
                'offline-suite-status.json',
                'offline-suite.stdout.log',
                'offline-suite.stderr.log'
            )) {
                $path = Join-Path $reportsRoot $name
                if (Test-Path -LiteralPath $path -PathType Leaf) {
                    $item = Get-Item -LiteralPath $path -Force
                    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                        throw "Guest report file is a reparse point: '$name'."
                    }
                    if ($item.Length -gt 16MB) {
                        throw "Guest report/log exceeds the 16 MiB transfer limit: '$name'."
                    }
                    [pscustomobject]@{ Name = $name; Path = $path; Length = [long]$item.Length }
                }
            }
        }
        $collected = @()
        $collectedBytes = [long]0
        foreach ($guestFile in @($guestFiles)) {
            $collectedBytes += [long]$guestFile.Length
            if ($collectedBytes -gt 32MB) {
                throw 'Guest report collection exceeds the 32 MiB total transfer limit.'
            }
            $destination = Join-Path $approvedRun.CollectedPath $guestFile.Name
            Copy-Item -FromSession $Session -Path $guestFile.Path -Destination $destination -Force -ErrorAction Stop
            $collected += [pscustomobject]@{
                Name = $guestFile.Name
                SHA256 = (Get-FileHash -LiteralPath $destination -Algorithm SHA256 -ErrorAction Stop).Hash
            }
        }
        if (Test-Path -LiteralPath (Join-Path $approvedRun.CollectedPath 'offline-suite-report.json') -PathType Leaf) {
            $report = Get-Content -LiteralPath (Join-Path $approvedRun.CollectedPath 'offline-suite-report.json') -Raw | ConvertFrom-Json
            if ($report.RunId -ne $runId -or $report.Suite -ne 'Offline16_4' -or
                $report.Result -notin @('PASS', 'FAIL', 'BLOCKED', 'CANCELLED')) {
                throw 'Collected guest report failed fixed identity/result validation.'
            }
            $approvedRun.Report.Result = [string]$report.Result
            $approvedRun.Report.ScenarioReport = 'offline-suite-report.json'
            $approvedRun.Report | Add-Member -NotePropertyName CompletedUtc `
                -NotePropertyValue ([string]$report.CompletedUtc) -Force
            $approvedRun.Report.GuestRunnerIsRunning = $false
            $approvedRun.Report | ConvertTo-Json -Depth 12 |
                Set-Content -LiteralPath $approvedRun.HostReportPath -Encoding UTF8
        }
        $collectionReport = [pscustomobject]@{
            RunId = $runId
            Result = $status.Result
            Status = $status
            Files = $collected
            CollectedUtc = [DateTime]::UtcNow.ToString('o')
        }
        $collectionReport | ConvertTo-Json -Depth 8 |
            Set-Content -LiteralPath (Join-Path $approvedRun.CollectedPath 'collection-report.json') -Encoding UTF8
        return [pscustomobject]@{
            Success = $true
            Operation = $operation
            RunId = $runId
            Result = $status.Result
            Status = $status
            CollectedFiles = $collected
            ReportDirectory = "artifacts\testlab\$runId\collected"
        }
    }
    if ($operation -ne 'Run') {
        throw "Unsupported bridge operation '$operation'."
    }
    if ($UseCurrentTestBaseline) {
        throw 'Installer, application smoke and EICAR operations require a confirmed clean checkpoint; current-baseline mode does not permit them.'
    }

    $allowedProperties = @(
        'Operation',
        'ArtifactKind',
        'ArtifactPath',
        'RunEicarTests',
        'EicarRunnerPublishPath'
    )
    $unknownProperties = @($properties | Where-Object { $_ -notin $allowedProperties })
    if ($unknownProperties.Count -gt 0) {
        throw "Run request contains unsupported fields: $($unknownProperties -join ', ')."
    }
    foreach ($requiredProperty in @('ArtifactKind', 'ArtifactPath', 'RunEicarTests')) {
        if (-not $Request.PSObject.Properties[$requiredProperty]) {
            throw "Run request is missing '$requiredProperty'."
        }
    }

    $artifactKind = [string]$Request.ArtifactKind
    if ($artifactKind -notin @('Publish', 'Installer')) {
        throw "Unsupported artifact kind '$artifactKind'."
    }
    if ($Request.RunEicarTests -isnot [bool]) {
        throw 'RunEicarTests must be a JSON boolean.'
    }
    if ($Request.PSObject.Properties['EicarRunnerPublishPath'] -and -not $Request.RunEicarTests) {
        throw 'An EICAR runner path is only accepted when RunEicarTests is true.'
    }

    $artifactType = if ($artifactKind -eq 'Publish') { 'Container' } else { 'Leaf' }
    $artifactPath = Resolve-ApprovedPath -RelativePath ([string]$Request.ArtifactPath) -AllowedRoot $distributionRoot -PathType $artifactType
    if ($artifactKind -eq 'Publish' -and
        -not (Test-Path -LiteralPath (Join-Path $artifactPath 'Relay.App.exe') -PathType Leaf)) {
        throw 'Publish artifacts must contain Relay.App.exe.'
    }
    if ($artifactKind -eq 'Installer' -and [IO.Path]::GetExtension($artifactPath) -ine '.exe') {
        throw 'Installer artifacts must be EXE files.'
    }
    if ($artifactKind -eq 'Installer' -and [IO.Path]::GetFileName($artifactPath) -notmatch '^RELAY.*\.exe$') {
        throw 'Only RELAY installer executables are accepted by the bridge.'
    }

    $eicarRunnerPath = $null
    if ($Request.RunEicarTests) {
        if (-not $Request.PSObject.Properties['EicarRunnerPublishPath'] -or
            [string]::IsNullOrWhiteSpace([string]$Request.EicarRunnerPublishPath)) {
            throw 'EICAR requests require a host-built runner publish path.'
        }
        $eicarRunnerPath = Resolve-ApprovedPath -RelativePath ([string]$Request.EicarRunnerPublishPath) -AllowedRoot $testLabArtifactsRoot -PathType Container
    }

    Assert-ApprovedTestLabSource

    $parameters = @{
        Session = $Session
        ArtifactKind = $artifactKind
        ArtifactPath = $artifactPath
        RepositoryRoot = $repositoryRoot
        SkipHostBuild = $true
        DeferHostSQLiteVerification = $true
        ConfirmCleanCheckpointApplied = $true
        ConfirmNoHostDriveRedirection = $true
        ConfirmOnlyDisposableGuestDisks = $true
    }
    if ($Request.RunEicarTests) {
        $parameters.RunEicarTests = $true
        $parameters.EicarRunnerPublishPath = $eicarRunnerPath
    }

    try {
        $runReport = & $testLabScript @parameters
        return [pscustomobject]@{
            Success = $true
            Operation = 'Run'
            RunId = $runReport.RunId
            Result = $runReport.Result
            ReportDirectory = $runReport.ReportDirectory
            SQLiteVerification = 'DEFERRED_TO_UNPRIVILEGED_HOST_PROCESS'
        }
    }
    catch {
        $message = $_.Exception.ToString()
        $newReportDirectory = $null
        $reportMatch = [regex]::Match($message, 'artifacts\\testlab\\Relay1640-[A-Za-z0-9-]+\\collected')
        if ($reportMatch.Success) {
            $newReportDirectory = $reportMatch.Value
        }
        return [pscustomobject]@{
            Success = $false
            Operation = 'Run'
            Error = $message
            ReportDirectory = $newReportDirectory
        }
    }
}

$script:lastVerifiedCheckpointRestore = $false
$baselineParameters = @{
    Session = $Session
    RepositoryRoot = $repositoryRoot
    InspectBaseline = $true
    DeferHostSQLiteVerification = $true
    ConfirmNoHostDriveRedirection = $true
    ConfirmOnlyDisposableGuestDisks = $true
}
if ($ConfirmCleanCheckpointApplied) { $baselineParameters.ConfirmCleanCheckpointApplied = $true }
else { $baselineParameters.UseCurrentTestBaseline = $true }
$baselineObservation = & $testLabScript @baselineParameters
if ($baselineObservation.Result -ne 'PASS' -or
    $baselineObservation.Scope -ne 'CurrentIsolationAndDefenderOnly' -or
    $baselineObservation.CleanInstallationVerified -or $baselineObservation.CheckpointRestored) {
    throw 'Read-only lab baseline inspection did not return the required bounded observation.'
}
if (-not [string]::IsNullOrWhiteSpace($SupervisorStatusPath)) {
    $statusPath = [IO.Path]::GetFullPath($SupervisorStatusPath)
    $statusDirectory = Split-Path -Parent $statusPath
    if (-not (Test-Path -LiteralPath $statusDirectory -PathType Container) -or
        ((Get-Item -LiteralPath $statusDirectory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        ((Test-Path -LiteralPath $statusPath -PathType Leaf) -and
            ((Get-Item -LiteralPath $statusPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint))) {
        throw 'Supervisor status path is missing or unsafe.'
    }
    $status = [pscustomobject]@{
        FormatVersion = 1
        State = 'Ready'
        VmId = [string]$PinnedVmId
        VmName = 'RELAY TEST LAB'
        BaselineScope = [string]$baselineObservation.Scope
        BaselineResult = [string]$baselineObservation.Result
        CleanInstallationVerified = $false
        CheckpointRestored = $false
        ObservedUtc = [DateTime]::UtcNow.ToString('o')
    }
    $temporaryStatusPath = $statusPath + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    [IO.File]::WriteAllText($temporaryStatusPath, ($status | ConvertTo-Json -Compress),
        [Text.UTF8Encoding]::new($false))
    if (Test-Path -LiteralPath $statusPath -PathType Leaf) {
        [IO.File]::Replace($temporaryStatusPath, $statusPath, $null, $true)
    }
    else {
        [IO.File]::Move($temporaryStatusPath, $statusPath)
    }
}
$readyDisplayed = $false
while ($true) {
    $pipeSecurity = [IO.Pipes.PipeSecurity]::new()
    $currentUserSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $currentUserRule = [IO.Pipes.PipeAccessRule]::new(
        $currentUserSid,
        [IO.Pipes.PipeAccessRights]::ReadWrite -bor [IO.Pipes.PipeAccessRights]::CreateNewInstance,
        [Security.AccessControl.AccessControlType]::Allow
    )
    $pipeSecurity.SetAccessRule($currentUserRule)
    if ($clientUserSecurityIdentifier.Value -ne $currentUserSid.Value) {
        $clientUserRule = [IO.Pipes.PipeAccessRule]::new(
            $clientUserSecurityIdentifier,
            [IO.Pipes.PipeAccessRights]::ReadWrite,
            [Security.AccessControl.AccessControlType]::Allow
        )
        $null = $pipeSecurity.AddAccessRule($clientUserRule)
    }
    $pipe = [IO.Pipes.NamedPipeServerStream]::new(
        $pipeName,
        [IO.Pipes.PipeDirection]::InOut,
        1,
        [IO.Pipes.PipeTransmissionMode]::Byte,
        [IO.Pipes.PipeOptions]::Asynchronous,
        4096,
        4096,
        $pipeSecurity
    )
    if (-not $readyDisplayed) {
        Write-Host "Relay Test Lab bridge ready. Pipe: \\.\pipe\$pipeName"
        Write-Host "Protected TestLab source: $testLabSourcePath"
        Write-Host 'Only Status, fixed StageAssets, StartOfflineSuite, GetRunStatus, StopRun, CollectRun, LaunchRelay, and fixed TestLab Publish/Installer requests are accepted. No arbitrary host commands are supported. Press Ctrl+C to stop.'
        $readyDisplayed = $true
    }
    $writer = $null
    $pending = $null
    try {
        $pending = $pipe.BeginWaitForConnection($null, $null)
        while (-not $pending.AsyncWaitHandle.WaitOne(5000)) {
            Assert-BridgeSessionsAlive
        }
        $pipe.EndWaitForConnection($pending)
        Assert-BridgeSessionsAlive
        $writer = [IO.StreamWriter]::new($pipe, [Text.Encoding]::UTF8, 1024, $true)
        try {
            $line = Read-BridgeRequestLine -Stream $pipe
            $request = ConvertFrom-Json -InputObject $line -ErrorAction Stop
            $response = Invoke-BridgeRequest -Request $request
        }
        catch {
            $response = [pscustomobject]@{
                Success = $false
                Error = $_.Exception.Message
            }
        }
        $writer.WriteLine(($response | ConvertTo-Json -Depth 6 -Compress))
        $writer.Flush()
    }
    finally {
        if ($writer) { $writer.Dispose() }
        if ($pending) { $pending.AsyncWaitHandle.Dispose() }
        if ($pipe) { $pipe.Dispose() }
}
}
