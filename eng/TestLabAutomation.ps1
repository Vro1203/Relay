#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter()]
    [ValidateSet('Run', 'Status', 'StopRun', 'CollectRun', 'ManageVm', 'Relay')]
    [string]$Action = 'Run',
    [Parameter()]
    [ValidateSet('Resources', 'Operations', 'Safety', 'ShieldFlow', 'Analysis', 'ConnectOffline',
        'UpdateSafety', 'Engines', 'Integrity', 'Presentation', 'Recovery', 'Storage', 'CotlStatic',
        'CotlImport', 'CotlCheck', 'CotlResolve', 'CotlUpdate', 'CotlPlan', 'CotlLoader', 'LaunchPreparation')]
    [string]$Batch = 'Resources',
    [Parameter()]
    [ValidateSet('Start', 'Stop', 'Restart', 'RestoreVerifiedCheckpoint')]
    [string]$VmAction,
    [Parameter()]
    [ValidateSet('Start', 'Status', 'Stop', 'Restart')]
    [string]$RelayAction,
    [Parameter()]
    [ValidatePattern('^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$')]
    [string]$RunId,
    [Parameter()]
    [ValidatePattern('^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$')]
    [string]$CotlImportRunId,
    [Parameter()]
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run the automation from a non-elevated PowerShell session.'
}

$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$bridgeClientPath = Join-Path $PSScriptRoot 'TestLabBridgeClient.ps1'
$runnerPath = Join-Path $PSScriptRoot 'TestLabRunner.ps1'

function Test-CommunicationFailure {
    param([System.Management.Automation.ErrorRecord]$ErrorRecord)
    $failure = $ErrorRecord.Exception
    while ($failure) {
        if ($failure -is [TimeoutException] -or $failure -is [IO.IOException]) { return $true }
        $failure = $failure.InnerException
    }
    return ($ErrorRecord.Exception.Message -eq 'The bridge returned no response.')
}

function Invoke-BridgeJson {
    param([hashtable]$Parameters)
    $output = @(& $bridgeClientPath @Parameters)
    if ($output.Count -ne 1 -or $output[0] -isnot [string]) {
        throw 'Bridge client returned an unexpected response shape.'
    }
    $response = ConvertFrom-Json -InputObject $output[0] -ErrorAction Stop
    if (-not $response.Success) {
        throw "Bridge operation failed: $($response.Error)"
    }
    return $response
}

function Wait-ForBridge {
    $taskName = 'RelayTestLab-16.4-Supervisor'
    $deadline = [DateTime]::UtcNow.AddMinutes(11)
    $lastFailure = $null
    $nextTaskStart = [DateTime]::MinValue
    $nextProgress = [DateTime]::UtcNow.AddSeconds(30)
    do {
        try {
            $response = Invoke-BridgeJson -Parameters @{ Status = $true }
            $guestName = $null
            if ($response.GuestName -is [string]) {
                $guestName = $response.GuestName
            }
            elseif ($null -ne $response.GuestName -and
                $null -ne $response.GuestName.PSObject.Properties['value']) {
                $guestName = [string]$response.GuestName.PSObject.Properties['value'].Value
            }
            if ($response.Operation -ne 'Status' -or
                $guestName -cne 'RELAY-TEST-LAB' -or
                $response.BaselineObservation.Result -ne 'PASS' -or
                $response.BaselineObservation.Scope -ne 'CurrentIsolationAndDefenderOnly' -or
                $response.BaselineObservation.VmConfiguration.IsolationVerified -ne $true -or
                $response.BaselineObservation.CleanInstallationVerified -ne $false -or
                $response.BaselineObservation.CheckpointRestored -ne $false) {
                throw 'Bridge status did not verify the configured guest and current isolation checks.'
            }
            return $response
        }
        catch {
            if (-not (Test-CommunicationFailure -ErrorRecord $_)) { throw }
            $lastFailure = $_
            if ([DateTime]::UtcNow -ge $nextTaskStart) {
                try {
                    Start-ScheduledTask -TaskName $taskName -ErrorAction Stop
                }
                catch {
                    throw "Bridge is unavailable and the protected supervisor task could not be started. Run the authorized task-access setup and retry: $($_.Exception.Message)"
                }
                $nextTaskStart = [DateTime]::UtcNow.AddMinutes(1)
                Write-Host 'Bridge is unavailable; the existing protected supervisor has been started or is already running.'
            }
            if ([DateTime]::UtcNow -ge $nextProgress) {
                Write-Host 'Still waiting for the isolated VM and PowerShell Direct connection; the supervisor will keep retrying.'
                $nextProgress = [DateTime]::UtcNow.AddSeconds(30)
            }
            Start-Sleep -Seconds 2
        }
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Bridge did not become ready within eleven minutes. The protected supervisor remains configured to retry; last communication error: $($lastFailure.Exception.Message)"
}

$null = Wait-ForBridge

switch ($Action) {
    'Status' {
        Invoke-BridgeJson -Parameters @{ Status = $true } | ConvertTo-Json -Depth 8
    }
    'ManageVm' {
        if ([string]::IsNullOrWhiteSpace($VmAction)) { throw 'ManageVm requires -VmAction.' }
        Invoke-BridgeJson -Parameters @{ ManageVm = $true; VmAction = $VmAction } | ConvertTo-Json -Depth 8
    }
    'Relay' {
        if ([string]::IsNullOrWhiteSpace($RelayAction) -or [string]::IsNullOrWhiteSpace($RunId)) {
            throw 'Relay requires -RelayAction and a verified -RunId.'
        }
        Invoke-BridgeJson -Parameters @{
            LaunchRelay = $true
            RelayAction = $RelayAction
            RunId = $RunId
        } |
            ConvertTo-Json -Depth 8
    }
    'StopRun' {
        if ([string]::IsNullOrWhiteSpace($RunId)) { throw 'StopRun requires -RunId.' }
        Invoke-BridgeJson -Parameters @{ StopRun = $true; RunId = $RunId } | ConvertTo-Json -Depth 8
    }
    'CollectRun' {
        if ([string]::IsNullOrWhiteSpace($RunId)) { throw 'CollectRun requires -RunId.' }
        Invoke-BridgeJson -Parameters @{ CollectRun = $true; RunId = $RunId } | ConvertTo-Json -Depth 8
    }
    'Run' {
        if ($Batch -in @('CotlCheck', 'CotlResolve', 'CotlUpdate', 'CotlPlan', 'CotlLoader') -and
            [string]::IsNullOrWhiteSpace($CotlImportRunId)) {
            throw "$Batch requires an existing verified -CotlImportRunId. No import is guessed or repeated."
        }

        $staged = @{}
        foreach ($assetSet in @('SHIELD', 'WALKI', 'UPDATES')) {
            $response = Invoke-BridgeJson -Parameters @{ StageAssets = $true; TestAssetSet = $assetSet }
            if ($response.Operation -ne 'StageAssets' -or $response.Result -ne 'PASS' -or
                $response.TestAssetSet -ne $assetSet -or
                [string]$response.RunId -notmatch '^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$') {
                throw "Staging '$assetSet' did not return a verified successful result."
            }
            $staged[$assetSet] = [string]$response.RunId
        }

        $cotlAssetRunId = $null
        if ($Batch -like 'Cotl*') {
            $response = Invoke-BridgeJson -Parameters @{ StageAssets = $true; TestAssetSet = 'COTL' }
            if ($response.Operation -ne 'StageAssets' -or $response.Result -ne 'PASS' -or
                $response.TestAssetSet -ne 'COTL' -or
                [string]$response.RunId -notmatch '^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$') {
                throw 'Staging COTL did not return a verified successful result.'
            }
            $cotlAssetRunId = [string]$response.RunId
        }

        $testRunId = if ($RunId) {
            $RunId
        }
        else {
            'Relay1640-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' +
                [Guid]::NewGuid().ToString('N').Substring(0, 8)
        }
        $runnerArguments = @{
            Action = 'Run'
            Batch = $Batch
            RunId = $testRunId
            ShieldAssetRunId = $staged.SHIELD
            WalkiAssetRunId = $staged.WALKI
            UpdatesAssetRunId = $staged.UPDATES
            SkipBuild = [bool]$SkipBuild
        }
        if ($cotlAssetRunId) { $runnerArguments.CotlAssetRunId = $cotlAssetRunId }
        if ($CotlImportRunId) { $runnerArguments.CotlImportRunId = $CotlImportRunId }
        & $runnerPath @runnerArguments
    }
}
