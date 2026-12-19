#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter()]
    [ValidateSet('Build', 'Run', 'Status', 'Stop', 'Collect')]
    [string]$Action = 'Run',

    [Parameter()]
    [ValidatePattern('^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$')]
    [string]$RunId,

    [Parameter()]
    [ValidatePattern('^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$')]
    [string]$ShieldAssetRunId,

    [Parameter()]
    [ValidatePattern('^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$')]
    [string]$WalkiAssetRunId,

    [Parameter()]
    [ValidatePattern('^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$')]
    [string]$UpdatesAssetRunId,

    [Parameter()]
    [ValidatePattern('^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$')]
    [string]$CotlAssetRunId,

    [Parameter()]
    [ValidatePattern('^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$')]
    [string]$CotlImportRunId,

    [Parameter()]
    [ValidateRange(1, 60)]
    [int]$PollSeconds = 5,

    [Parameter()]
    [ValidateRange(1, 180)]
    [int]$TimeoutMinutes = 45,

    [Parameter()]
    [ValidateSet('Resources', 'Operations', 'Safety', 'ShieldFlow', 'Analysis', 'ConnectOffline', 'UpdateSafety', 'Engines', 'Integrity', 'Presentation', 'Recovery', 'Storage', 'CotlStatic', 'CotlImport', 'CotlCheck', 'CotlResolve', 'CotlUpdate', 'CotlPlan', 'CotlLoader', 'LaunchPreparation')]
    [string]$Batch = 'Resources',

    [Parameter()]
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'TestLabRunner must run as a normal, non-elevated host process.'
}

$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$clientPath = Join-Path $PSScriptRoot 'TestLabBridgeClient.ps1'
$publishPath = Join-Path $repositoryRoot 'artifacts\testlab\scenario-runner-publish'

function Invoke-BridgeClient {
    param(
        [Parameter(Mandatory = $true)][hashtable]$Arguments,
        [Parameter()][switch]$RetrySafe
    )

    $attempt = 0
    do {
        $attempt++
        try {
            $output = @(& $clientPath @Arguments)
            if ($output.Count -ne 1 -or $output[0] -isnot [string]) {
                throw 'Bridge client returned an unexpected response shape.'
            }
            $response = ConvertFrom-Json -InputObject $output[0] -ErrorAction Stop
            if (-not $response.Success) {
                throw "Bridge operation failed: $($response.Error)"
            }
            return $response
        }
        catch {
            $failure = $_.Exception
            $isCommunicationFailure = $false
            while ($failure) {
                if ($failure -is [TimeoutException] -or $failure -is [IO.IOException]) {
                    $isCommunicationFailure = $true
                    break
                }
                $failure = $failure.InnerException
            }
            if (-not $isCommunicationFailure) {
                $isCommunicationFailure = $_.Exception.Message -eq 'The bridge returned no response.'
            }
            if (-not $RetrySafe -or -not $isCommunicationFailure -or $attempt -ge 3) {
                throw
            }
            Write-Warning "Bridge communication attempt $attempt failed; retrying the same read-only/idempotent request."
            Start-Sleep -Seconds 2
        }
    } while ($attempt -lt 3)
}

function Invoke-RunnerBuild {
    $dotnet = (Get-Command dotnet -ErrorAction Stop).Source
    $project = Join-Path $PSScriptRoot 'TestLabScenarioRunner\TestLabScenarioRunner.csproj'
    $buildArguments = @(
        'build', $project,
        '--configuration', 'Release',
        '--runtime', 'win-x64',
        '--self-contained', 'true',
        '--no-restore',
        '-p:RuntimeIdentifier=win-x64',
        '-p:SelfContained=true'
    )
    & $dotnet @buildArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Host scenario runner build failed with exit code $LASTEXITCODE."
    }

    $publishArguments = @(
        'publish', $project,
        '--configuration', 'Release',
        '--runtime', 'win-x64',
        '--self-contained', 'true',
        '--no-build',
        '--no-restore',
        '-p:BuildProjectReferences=false',
        '-p:RuntimeIdentifier=win-x64',
        '-p:SelfContained=true',
        '--output', $publishPath,
        '-p:PublishSingleFile=false',
        '-p:DebugType=None',
        '-p:DebugSymbols=false'
    )
    & $dotnet @publishArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Host scenario runner publish failed with exit code $LASTEXITCODE."
    }
}

switch ($Action) {
    'Build' {
        Invoke-RunnerBuild
        $runnerPath = Join-Path $publishPath 'TestLabScenarioRunner.exe'
        if (-not (Test-Path -LiteralPath $runnerPath -PathType Leaf)) {
            throw 'Runner publish completed without the required Windows executable.'
        }
        $runtimeConfig = Get-Content -LiteralPath (Join-Path $publishPath 'TestLabScenarioRunner.runtimeconfig.json') -Raw |
            ConvertFrom-Json
        $dependencies = Get-Content -LiteralPath (Join-Path $publishPath 'TestLabScenarioRunner.deps.json') -Raw |
            ConvertFrom-Json
        if ($dependencies.runtimeTarget.name -ne '.NETCoreApp,Version=v10.0/win-x64' -or
            @($runtimeConfig.runtimeOptions.includedFrameworks |
                Where-Object { $_.name -eq 'Microsoft.NETCore.App' -and $_.version -like '10.*' }).Count -ne 1) {
            throw 'Runner publish is not self-contained .NET 10 for win-x64.'
        }
        $runnerHash = (Get-FileHash -LiteralPath $runnerPath -Algorithm SHA256 -ErrorAction Stop).Hash
        Write-Output ([pscustomobject]@{
            Result = 'PASS'
            Runtime = $dependencies.runtimeTarget.name
            RunnerSHA256 = $runnerHash
            PublishPath = $publishPath
        } | ConvertTo-Json -Depth 4)
    }
    'Run' {
        if ([string]::IsNullOrWhiteSpace($ShieldAssetRunId) -or
            [string]::IsNullOrWhiteSpace($WalkiAssetRunId) -or
            [string]::IsNullOrWhiteSpace($UpdatesAssetRunId)) {
            throw 'Run requires successful staged SHIELD, WALKI and UPDATES RunIds.'
        }
        if ($Batch -in @('CotlStatic', 'CotlImport', 'CotlCheck', 'CotlResolve', 'CotlUpdate', 'CotlPlan', 'CotlLoader') -and [string]::IsNullOrWhiteSpace($CotlAssetRunId)) {
            throw "$Batch requires a successful staged COTL RunId."
        }
        if ($Batch -in @('CotlCheck', 'CotlResolve', 'CotlUpdate', 'CotlPlan', 'CotlLoader') -and [string]::IsNullOrWhiteSpace($CotlImportRunId)) {
            throw "$Batch requires a successful CotlImport RunId."
        }
        if ([string]::IsNullOrWhiteSpace($RunId)) {
            $RunId = 'Relay1640-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' +
                [Guid]::NewGuid().ToString('N').Substring(0, 8)
        }
        if (-not $SkipBuild) {
            Invoke-RunnerBuild
        }
        if (-not (Test-Path -LiteralPath (Join-Path $publishPath 'TestLabScenarioRunner.exe') -PathType Leaf)) {
            throw 'The verified scenario runner publish is missing. Build it on the host before starting the VM run.'
        }
        @{ Batch = $Batch; CotlAssetRunId = $CotlAssetRunId; CotlImportRunId = $CotlImportRunId } | ConvertTo-Json -Compress |
            Set-Content -LiteralPath (Join-Path $publishPath 'audit-batch.json') -Encoding UTF8

        Write-Host "Offline16_4 RunId: $RunId"
        $start = Invoke-BridgeClient -Arguments @{
            StartOfflineSuite = $true
            RunId = $RunId
            ShieldAssetRunId = $ShieldAssetRunId
            WalkiAssetRunId = $WalkiAssetRunId
            UpdatesAssetRunId = $UpdatesAssetRunId
        }
        if ($start.Result -notin @('STARTING', 'RUNNING', 'PASS', 'FAIL', 'BLOCKED', 'CANCELLED', 'INTERRUPTED', 'NOT_STARTED')) {
            throw "Bridge returned unexpected start result '$($start.Result)'."
        }

        $deadline = [DateTime]::UtcNow.AddMinutes($TimeoutMinutes)
        do {
            if ($start.Result -in @('PASS', 'FAIL', 'BLOCKED', 'CANCELLED', 'INTERRUPTED', 'NOT_STARTED')) {
                break
            }
            Start-Sleep -Seconds $PollSeconds
            $statusResponse = Invoke-BridgeClient -Arguments @{ GetRunStatus = $true; RunId = $RunId } -RetrySafe
            $status = $statusResponse.Status
            Write-Host ("{0}: {1} (steps={2}, pid={3})" -f
                $status.Result, $status.CurrentStep, $status.CompletedSteps, $status.ProcessId)
            $start.Result = [string]$status.Result
        } while ([DateTime]::UtcNow -lt $deadline)

        if ($start.Result -in @('STARTING', 'RUNNING', 'CANCEL_REQUESTED')) {
            throw "Run remains active or status is unavailable. Use -Action Status, Stop or Collect with RunId '$RunId'."
        }
        $collected = Invoke-BridgeClient -Arguments @{ CollectRun = $true; RunId = $RunId } -RetrySafe
        $collected | ConvertTo-Json -Depth 8
        if ($start.Result -ne 'PASS') {
            throw "Offline16_4 suite ended with '$($start.Result)'. Review artifacts\testlab\$RunId\collected."
        }
    }
    'Status' {
        if ([string]::IsNullOrWhiteSpace($RunId)) {
            throw 'Status requires -RunId.'
        }
        $response = Invoke-BridgeClient -Arguments @{ GetRunStatus = $true; RunId = $RunId } -RetrySafe
        $response.Status | ConvertTo-Json -Depth 6
    }
    'Stop' {
        if ([string]::IsNullOrWhiteSpace($RunId)) {
            throw 'Stop requires -RunId.'
        }
        $response = Invoke-BridgeClient -Arguments @{ StopRun = $true; RunId = $RunId } -RetrySafe
        $response.Status | ConvertTo-Json -Depth 6
    }
    'Collect' {
        if ([string]::IsNullOrWhiteSpace($RunId)) {
            throw 'Collect requires -RunId.'
        }
        $response = Invoke-BridgeClient -Arguments @{ CollectRun = $true; RunId = $RunId } -RetrySafe
        $response | ConvertTo-Json -Depth 8
    }
}
