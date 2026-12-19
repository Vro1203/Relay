#requires -Version 5.1
[CmdletBinding(DefaultParameterSetName = 'Run')]
param(
    [Parameter(Mandatory = $true, ParameterSetName = 'Run')]
    [ValidateSet('Publish', 'Installer')]
    [string]$ArtifactKind,

    [Parameter(Mandatory = $true, ParameterSetName = 'Run')]
    [string]$ArtifactPath,

    [Parameter(ParameterSetName = 'Run')]
    [switch]$RunEicarTests,

    [Parameter(ParameterSetName = 'Run')]
    [string]$EicarRunnerPublishPath,

    [Parameter(Mandatory = $true, ParameterSetName = 'Status')]
    [switch]$Status,

    [Parameter(Mandatory = $true, ParameterSetName = 'StageAssets')]
    [switch]$StageAssets,

    [Parameter(Mandatory = $true, ParameterSetName = 'StageAssets')]
    [ValidateSet('COTL', 'SHIELD', 'WALKI', 'UPDATES')]
    [string]$TestAssetSet,

    [Parameter(Mandatory = $true, ParameterSetName = 'StartOfflineSuite')]
    [switch]$StartOfflineSuite,

    [Parameter(Mandatory = $true, ParameterSetName = 'StartOfflineSuite')]
    [ValidatePattern('^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$')]
    [string]$ShieldAssetRunId,

    [Parameter(Mandatory = $true, ParameterSetName = 'StartOfflineSuite')]
    [ValidatePattern('^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$')]
    [string]$WalkiAssetRunId,

    [Parameter(Mandatory = $true, ParameterSetName = 'StartOfflineSuite')]
    [ValidatePattern('^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$')]
    [string]$UpdatesAssetRunId,

    [Parameter(Mandatory = $true, ParameterSetName = 'GetRunStatus')]
    [switch]$GetRunStatus,

    [Parameter(Mandatory = $true, ParameterSetName = 'StopRun')]
    [switch]$StopRun,

    [Parameter(Mandatory = $true, ParameterSetName = 'CollectRun')]
    [switch]$CollectRun,

    [Parameter(Mandatory = $true, ParameterSetName = 'LaunchRelay')]
    [switch]$LaunchRelay,

    [Parameter(Mandatory = $true, ParameterSetName = 'LaunchRelay')]
    [ValidateSet('Start', 'Status', 'Stop', 'Restart')]
    [string]$RelayAction,

    [Parameter(Mandatory = $true, ParameterSetName = 'VmLifecycle')]
    [switch]$ManageVm,

    [Parameter(Mandatory = $true, ParameterSetName = 'VmLifecycle')]
    [ValidateSet('Start', 'Stop', 'Restart', 'RestoreVerifiedCheckpoint')]
    [string]$VmAction,

    [Parameter(Mandatory = $true, ParameterSetName = 'StartOfflineSuite')]
    [Parameter(Mandatory = $true, ParameterSetName = 'GetRunStatus')]
    [Parameter(Mandatory = $true, ParameterSetName = 'StopRun')]
    [Parameter(Mandatory = $true, ParameterSetName = 'CollectRun')]
    [Parameter(Mandatory = $true, ParameterSetName = 'LaunchRelay')]
    [ValidatePattern('^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$')]
    [string]$RunId
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this client from normal, non-elevated VS Code. Only the bridge terminal should hold Hyper-V authorization.'
}

$request = if ($PSCmdlet.ParameterSetName -eq 'Status') {
    [pscustomobject]@{ Operation = 'Status' }
}
elseif ($PSCmdlet.ParameterSetName -eq 'StageAssets') {
    [pscustomobject]@{
        Operation = 'StageAssets'
        TestAssetSet = $TestAssetSet
    }
}
elseif ($PSCmdlet.ParameterSetName -eq 'StartOfflineSuite') {
    [pscustomobject]@{
        Operation = 'StartOfflineSuite'
        RunId = $RunId
        ShieldAssetRunId = $ShieldAssetRunId
        WalkiAssetRunId = $WalkiAssetRunId
        UpdatesAssetRunId = $UpdatesAssetRunId
    }
}
elseif ($PSCmdlet.ParameterSetName -eq 'GetRunStatus') {
    [pscustomobject]@{
        Operation = 'GetRunStatus'
        RunId = $RunId
    }
}
elseif ($PSCmdlet.ParameterSetName -eq 'StopRun') {
    [pscustomobject]@{
        Operation = 'StopRun'
        RunId = $RunId
    }
}
elseif ($PSCmdlet.ParameterSetName -eq 'CollectRun') {
    [pscustomobject]@{
        Operation = 'CollectRun'
        RunId = $RunId
    }
}
elseif ($PSCmdlet.ParameterSetName -eq 'LaunchRelay') {
    [pscustomobject]@{
        Operation = 'LaunchRelay'
        Action = $RelayAction
        RunId = $RunId
    }
}
elseif ($PSCmdlet.ParameterSetName -eq 'VmLifecycle') {
    [pscustomobject]@{
        Operation = 'VmLifecycle'
        Action = $VmAction
    }
}
else {
    if ($RunEicarTests -and [string]::IsNullOrWhiteSpace($EicarRunnerPublishPath)) {
        throw '-RunEicarTests requires an existing host-built -EicarRunnerPublishPath.'
    }
    if (-not $RunEicarTests -and -not [string]::IsNullOrWhiteSpace($EicarRunnerPublishPath)) {
        throw '-EicarRunnerPublishPath requires -RunEicarTests.'
    }
    $runRequest = [ordered]@{
        Operation = 'Run'
        ArtifactKind = $ArtifactKind
        ArtifactPath = $ArtifactPath
        RunEicarTests = [bool]$RunEicarTests
    }
    if ($RunEicarTests) {
        $runRequest.EicarRunnerPublishPath = $EicarRunnerPublishPath
    }
    [pscustomobject]$runRequest
}

$pipe = [IO.Pipes.NamedPipeClientStream]::new(
    '.',
    'RelayTestLab-16.4',
    [IO.Pipes.PipeDirection]::InOut,
    [IO.Pipes.PipeOptions]::None
)
$reader = $null
$writer = $null
try {
    $pipe.Connect(5000)
    $reader = [IO.StreamReader]::new($pipe, [Text.Encoding]::UTF8, $false, 1024, $true)
    $writer = [IO.StreamWriter]::new($pipe, [Text.Encoding]::UTF8, 1024, $true)
    $writer.WriteLine(($request | ConvertTo-Json -Depth 4 -Compress))
    $writer.Flush()
    $responseLine = $reader.ReadLine()
    if ([string]::IsNullOrWhiteSpace($responseLine)) {
        throw 'The bridge returned no response.'
    }
    $response = ConvertFrom-Json -InputObject $responseLine -ErrorAction Stop
    if (-not $response.Success) {
        $response | ConvertTo-Json -Depth 6 -Compress
        throw "Bridge operation '$($request.Operation)' failed: $($response.Error)"
    }

    if ($request.Operation -eq 'Run' -and
        $response.SQLiteVerification -eq 'DEFERRED_TO_UNPRIVILEGED_HOST_PROCESS') {
        if ([string]::IsNullOrWhiteSpace([string]$response.ReportDirectory)) {
            throw 'The bridge did not return a report directory for the deferred SQLite verification.'
        }
        $repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
        $reportDirectory = [IO.Path]::GetFullPath((Join-Path $repositoryRoot ([string]$response.ReportDirectory)))
        $collectedRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts\testlab')).TrimEnd('\') + '\'
        if (-not $reportDirectory.StartsWith($collectedRoot, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'The bridge report path is outside artifacts\testlab.'
        }
        $databasePath = Join-Path $reportDirectory 'relay.db'
        if (-not (Test-Path -LiteralPath $databasePath -PathType Leaf)) {
            throw "The collected Relay database is missing: '$databasePath'."
        }

        $python = Get-Command python -ErrorAction Stop
        $pythonVersion = & $python.Source --version 2>&1
        if ($LASTEXITCODE -ne 0 -or ($pythonVersion -join ' ') -notmatch '^Python 3\.') {
            throw 'Python 3 is required in the non-elevated VS Code process for read-only SQLite verification.'
        }
        $databaseHashBefore = (Get-FileHash -LiteralPath $databasePath -Algorithm SHA256).Hash
        $sqliteScript = "import json,sqlite3,sys; from pathlib import Path; p=Path(sys.argv[1]).resolve().as_uri()+'?mode=ro'; c=sqlite3.connect(p,uri=True); r=c.execute('pragma integrity_check').fetchone()[0]; f=list(c.execute('pragma foreign_key_check')); t=c.execute('select count(*) from sqlite_master where type=?',('table',)).fetchone()[0]; c.close(); print(json.dumps({'integrity_check':r,'foreign_key_errors':len(f),'table_count':t})); sys.exit(0 if r=='ok' and not f else 1)"
        $sqliteOutput = & $python.Source -c $sqliteScript $databasePath
        $sqliteExitCode = $LASTEXITCODE
        $databaseHashAfter = (Get-FileHash -LiteralPath $databasePath -Algorithm SHA256).Hash
        if ($databaseHashBefore -ne $databaseHashAfter) {
            throw 'Read-only SQLite verification changed the collected database file.'
        }
        if ($sqliteExitCode -ne 0) {
            throw "Collected SQLite verification failed: $sqliteOutput"
        }
        $sqliteDetails = $sqliteOutput | ConvertFrom-Json
        if ($sqliteDetails.integrity_check -ne 'ok' -or
            [int]$sqliteDetails.foreign_key_errors -ne 0 -or
            [int]$sqliteDetails.table_count -ne 35) {
            throw "Collected SQLite checks did not match the expected 16.4 schema: $sqliteOutput"
        }
        $sqliteReport = [pscustomobject]@{
            Status = 'PASS'
            DatabaseSHA256 = $databaseHashBefore
            IntegrityCheck = $sqliteDetails.integrity_check
            ForeignKeyErrors = [int]$sqliteDetails.foreign_key_errors
            TableCount = [int]$sqliteDetails.table_count
            VerifiedBy = 'UnprivilegedLocalProcess'
            CompletedUtc = [DateTime]::UtcNow.ToString('o')
        }
        $sqliteReportPath = Join-Path $reportDirectory 'sqlite-readonly-verification.json'
        $sqliteReport | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $sqliteReportPath -Encoding UTF8
        $response | Add-Member -NotePropertyName SQLiteVerification -NotePropertyValue 'PASS' -Force
        $response | Add-Member -NotePropertyName SQLiteVerificationReport -NotePropertyValue $sqliteReportPath -Force
        $response.Result = 'PASS'
    }

    $response | ConvertTo-Json -Depth 6 -Compress
}
finally {
    if ($writer) { $writer.Dispose() }
    if ($reader) { $reader.Dispose() }
    if ($pipe) { $pipe.Dispose() }
}
