#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter()]
    [ValidateSet('PreflightOnly', 'StageAndInstall', 'Install', 'Resume', 'Rollback')]
    [string]$Mode = 'PreflightOnly',
    [Parameter()]
    [string]$RepositoryRoot = (Join-Path $PSScriptRoot '..'),
    [Parameter()]
    [string]$WindowsIsoPath = (Join-Path $env:USERPROFILE 'Downloads\Windows11_Client_x64_pl-pl_26300_9457.iso'),
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string]$ExpectedInstallerSha256
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$expectedIsoSha256 = '0EADDDD47A6D6D4524DF40CBD9B779C32DF222F7D2000DE2B82A000CA9C5470F'
$expectedVmName = 'RELAY TEST LAB'
$expectedGuestName = 'RELAY-TEST-LAB'
$expectedTaskName = 'RelayTestLab-16.4-Supervisor'
$expectedCheckpointName = 'RELAY LAB READY'
$expectedHelperSha256 = '5DD6E761E079887CC6ABE776EFBD0BE16E7B24DCD688F11C5FF6CDC7EF2C5788'
$transactionStageNames = @(
    'Prepared',
    'MediaAttached',
    'Booting',
    'CredentialsRotated',
    'GuestConfigured',
    'FreshDiskBooted',
    'CheckpointCreated',
    'CheckpointRestored',
    'Completed',
    'RolledBack'
)

function Get-FileSha256 {
    param([Parameter(Mandatory = $true)][string]$Path)
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256 -ErrorAction Stop).Hash.ToUpperInvariant()
}

function Assert-RegularPath {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter()][switch]$MustExist,
        [Parameter()][switch]$Directory,
        [Parameter()][long]$MaximumFileBytes = 20GB
    )
    if ($MustExist -and -not (Test-Path -LiteralPath $Path)) {
        throw "Required path is missing: '$Path'."
    }
    if (Test-Path -LiteralPath $Path) {
        $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            ($Directory -and -not $item.PSIsContainer) -or
            (-not $Directory -and $item.PSIsContainer) -or
            (-not $Directory -and -not $item.PSIsContainer -and $item.Length -gt $MaximumFileBytes)) {
            throw "Refusing an unsafe, unexpected, or oversized path: '$Path'."
        }
    }
}

function Assert-AdminSystemOnlyAcl {
    param([Parameter(Mandatory = $true)][string]$Path)
    $acl = Get-Acl -LiteralPath $Path -ErrorAction Stop
    $allowedSids = @('S-1-5-18', 'S-1-5-32-544')
    if (-not $acl.AreAccessRulesProtected -or
        $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $allowedSids) {
        throw "Trusted bootstrap path '$Path' must be owned by SYSTEM/Administrators and have protected ACLs."
    }
    foreach ($rule in $acl.Access) {
        if ($rule.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and
            $rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -notin $allowedSids) {
            throw "Trusted bootstrap path '$Path' grants access outside SYSTEM and Administrators."
        }
    }
    foreach ($sid in $allowedSids) {
        $matchingRules = @($acl.Access | Where-Object {
            $_.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and
            $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -eq $sid -and
            (($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::FullControl) -eq
                [Security.AccessControl.FileSystemRights]::FullControl)
        })
        if ($matchingRules.Count -eq 0) {
            throw "Trusted bootstrap path '$Path' does not grant FullControl to required service principals."
        }
    }
}

function Assert-OwnerRightsAclProtection {
    param([Parameter(Mandatory = $true)][string]$Path)
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Protected transaction data '$Path' must be a regular, non-reparse file."
    }
    $acl = Get-Acl -LiteralPath $item.FullName -ErrorAction Stop
    $ownerRightsSid = [Security.Principal.SecurityIdentifier]::new('S-1-3-4')
    $matchingRules = @($acl.Access | Where-Object {
        $_.AccessControlType -eq [Security.AccessControl.AccessControlType]::Deny -and
        $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -eq $ownerRightsSid.Value -and
        (($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::ChangePermissions) -ne 0) -and
        (($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::TakeOwnership) -ne 0)
    })
    if ($matchingRules.Count -eq 0) {
        throw "Protected transaction file '$Path' does not prevent its owner from weakening access controls."
    }
}

function Protect-TransactionFile {
    param([Parameter(Mandatory = $true)][string]$Path)
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Transaction data '$Path' must be a regular, non-reparse file."
    }
    $acl = Get-Acl -LiteralPath $item.FullName -ErrorAction Stop
    $ownerRightsSid = [Security.Principal.SecurityIdentifier]::new('S-1-3-4')
    $denyOwnerAclChange = [Security.AccessControl.FileSystemAccessRule]::new(
        $ownerRightsSid,
        ([Security.AccessControl.FileSystemRights]::ChangePermissions -bor
            [Security.AccessControl.FileSystemRights]::TakeOwnership),
        [Security.AccessControl.AccessControlType]::Deny)
    $acl.AddAccessRule($denyOwnerAclChange)
    Set-Acl -LiteralPath $item.FullName -AclObject $acl -ErrorAction Stop
    Assert-OwnerRightsAclProtection -Path $item.FullName
}

function Assert-ProtectedBootstrapConfiguration {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter()][switch]$Directory
    )

    if ($Directory) {
        Assert-RegularPath -Path $Path -MustExist -Directory
    }
    else {
        Assert-RegularPath -Path $Path -MustExist
    }
    $acl = Get-Acl -LiteralPath $Path -ErrorAction Stop
    $allowedOwners = @('S-1-5-18', 'S-1-5-32-544')
    if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $allowedOwners -or
        ($Directory -and -not $acl.AreAccessRulesProtected)) {
        throw "Protected supervisor configuration '$Path' has an untrusted owner."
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
        if ($rule.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow) { continue }
        $sid = $rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
        if ($sid -notin $allowedOwners -and ($rule.FileSystemRights -band $writeRights) -ne 0) {
            throw "Protected supervisor configuration '$Path' grants write access outside SYSTEM and Administrators."
        }
    }
}

function New-ProtectedBootstrapDirectory {
    param([Parameter(Mandatory = $true)][string]$Path)

    $security = [Security.AccessControl.DirectorySecurity]::new()
    $security.SetAccessRuleProtection($true, $false)
    $administratorsSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $systemSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $security.SetOwner($administratorsSid)
    foreach ($sid in @($administratorsSid, $systemSid)) {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new(
            $sid,
            [Security.AccessControl.FileSystemRights]::FullControl,
            [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
                [Security.AccessControl.InheritanceFlags]::ObjectInherit,
            [Security.AccessControl.PropagationFlags]::None,
            [Security.AccessControl.AccessControlType]::Allow)
        $security.AddAccessRule($rule)
    }
    [IO.Directory]::CreateDirectory($Path, $security) | Out-Null
}

function Write-ProtectedBootstrapFailure {
    param(
        [Parameter(Mandatory = $true)][string]$ProtectedRoot,
        [Parameter(Mandatory = $true)][string]$Operation,
        [Parameter(Mandatory = $true)][System.Management.Automation.ErrorRecord]$Failure
    )

    Assert-ProtectedBootstrapConfiguration -Path $ProtectedRoot -Directory
    $logRoot = Join-Path $ProtectedRoot 'BootstrapLogs'
    if (-not (Test-Path -LiteralPath $logRoot)) {
        New-ProtectedBootstrapDirectory -Path $logRoot
    }
    Assert-RegularPath -Path $logRoot -MustExist -Directory
    Assert-AdminSystemOnlyAcl -Path $logRoot
    $logPath = Join-Path $logRoot ('failure-' + [Guid]::NewGuid().ToString('N') + '.log')
    $content = @(
        'UTC: ' + [DateTime]::UtcNow.ToString('o')
        'Mode: ' + $Operation
        'Exception: ' + $Failure.Exception.GetType().FullName
        'Message: ' + $Failure.Exception.Message
        'ErrorId: ' + $Failure.FullyQualifiedErrorId
        'Position: ' + $Failure.InvocationInfo.PositionMessage
        'Stack: ' + $Failure.ScriptStackTrace
    ) -join [Environment]::NewLine
    $stream = [IO.File]::Open($logPath, [IO.FileMode]::CreateNew,
        [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $bytes = [Text.UTF8Encoding]::new($false).GetBytes($content)
        $stream.Write($bytes, 0, $bytes.Length)
        $stream.Flush($true)
    }
    finally {
        $stream.Dispose()
    }
    Assert-AdminSystemOnlyAcl -Path $logPath
    return $logPath
}

function Protect-StagedBootstrapFile {
    param([Parameter(Mandatory = $true)][string]$Path)

    $security = [Security.AccessControl.FileSecurity]::new()
    $security.SetAccessRuleProtection($true, $false)
    $administratorsSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $systemSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $security.SetOwner($administratorsSid)
    foreach ($sid in @($administratorsSid, $systemSid)) {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new(
            $sid,
            [Security.AccessControl.FileSystemRights]::FullControl,
            [Security.AccessControl.AccessControlType]::Allow)
        $security.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $Path -AclObject $security -ErrorAction Stop
}

function Assert-ProtectedBootstrapBundle {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][System.Collections.IDictionary]$ExpectedFiles
    )

    Assert-RegularPath -Path $Path -MustExist -Directory
    Assert-AdminSystemOnlyAcl -Path $Path
    $actualNames = @(Get-ChildItem -LiteralPath $Path -Force -File -ErrorAction Stop |
        ForEach-Object { $_.Name } | Sort-Object)
    $expectedNames = @($ExpectedFiles.Keys | Sort-Object)
    if (Compare-Object -ReferenceObject $expectedNames -DifferenceObject $actualNames) {
        throw "Protected bootstrap directory '$Path' contains an unexpected file set."
    }

    foreach ($name in $ExpectedFiles.Keys) {
        $filePath = Join-Path $Path $name
        Assert-RegularPath -Path $filePath -MustExist
        Assert-AdminSystemOnlyAcl -Path $filePath
        if ((Get-FileSha256 -Path $filePath) -cne $ExpectedFiles[$name]) {
            throw "Protected bootstrap file '$name' does not match its approved SHA-256."
        }
    }
}

function Stage-TrustedBootstrapBundle {
    param(
        [Parameter(Mandatory = $true)][string]$ExpectedInstallerHash,
        [Parameter(Mandatory = $true)][string]$RepositoryRootPath
    )

    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'StageAndInstall requires an explicitly UAC-authorized PowerShell process.'
    }

    if ((Get-FileSha256 -Path $runningScriptPath) -cne $ExpectedInstallerHash.ToUpperInvariant()) {
        throw 'The workspace bootstrap installer does not match the SHA-256 supplied for this UAC run.'
    }
    Assert-RegularPath -Path $RepositoryRootPath -MustExist -Directory
    Assert-RegularPath -Path (Join-Path $RepositoryRootPath 'eng') -MustExist -Directory

    $configurationPath = Join-Path $protectedRoot 'config.json'
    Assert-ProtectedBootstrapConfiguration -Path $protectedRoot -Directory
    Assert-ProtectedBootstrapConfiguration -Path $configurationPath
    $configuration = Get-Content -LiteralPath $configurationPath -Raw -ErrorAction Stop |
        ConvertFrom-Json -ErrorAction Stop
    if ($configuration.FormatVersion -ne 1 -or
        $configuration.VmName -cne $expectedVmName -or
        $configuration.VmId -notmatch '^[0-9a-fA-F-]{36}$' -or
        -not [string]::Equals([IO.Path]::GetFullPath([string]$configuration.RepositoryRoot),
            [IO.Path]::GetFullPath($RepositoryRootPath), [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Protected supervisor configuration does not pin this repository and the existing RELAY TEST LAB VM.'
    }

    $expectedIsolationHash = [string]$configuration.ExpectedHashes.Isolation
    if ($expectedIsolationHash -notmatch '^[0-9A-Fa-f]{64}$' -or
        (Get-FileSha256 -Path $isolationPath) -cne $expectedIsolationHash.ToUpperInvariant()) {
        throw 'The VM isolation verifier does not match the protected supervisor hash pin.'
    }
    if ((Get-FileSha256 -Path $modulePath) -cne $expectedHelperSha256) {
        throw 'The bootstrap helper module does not match its reviewed SHA-256.'
    }

    $expectedFiles = [ordered]@{
        'Install-TestLabBaseline.ps1' = $ExpectedInstallerHash.ToUpperInvariant()
        'TestLabBaselineBootstrap.psm1' = $expectedHelperSha256
        'TestLabVmIsolation.ps1' = $expectedIsolationHash.ToUpperInvariant()
    }
    $trustedCodeRoot = Join-Path $trustedCodeBase $ExpectedInstallerHash.ToUpperInvariant()
    if (Test-Path -LiteralPath $trustedCodeBase) {
        Assert-RegularPath -Path $trustedCodeBase -MustExist -Directory
        Assert-AdminSystemOnlyAcl -Path $trustedCodeBase
    }
    else {
        New-ProtectedBootstrapDirectory -Path $trustedCodeBase
        Assert-AdminSystemOnlyAcl -Path $trustedCodeBase
    }

    if (Test-Path -LiteralPath $trustedCodeRoot) {
        Assert-ProtectedBootstrapBundle -Path $trustedCodeRoot -ExpectedFiles $expectedFiles
        return (Join-Path $trustedCodeRoot 'Install-TestLabBaseline.ps1')
    }

    $temporaryRoot = Join-Path $trustedCodeBase ('.staging-' + [Guid]::NewGuid().ToString('N'))
    try {
        New-ProtectedBootstrapDirectory -Path $temporaryRoot
        $sources = [ordered]@{
            'Install-TestLabBaseline.ps1' = $runningScriptPath
            'TestLabBaselineBootstrap.psm1' = $modulePath
            'TestLabVmIsolation.ps1' = $isolationPath
        }
        foreach ($name in $sources.Keys) {
            Assert-RegularPath -Path $sources[$name] -MustExist
            $destination = Join-Path $temporaryRoot $name
            [IO.File]::Copy($sources[$name], $destination, $false)
            Protect-StagedBootstrapFile -Path $destination
        }
        Assert-ProtectedBootstrapBundle -Path $temporaryRoot -ExpectedFiles $expectedFiles
        [IO.Directory]::Move($temporaryRoot, $trustedCodeRoot)
        $temporaryRoot = $null
        Assert-ProtectedBootstrapBundle -Path $trustedCodeRoot -ExpectedFiles $expectedFiles
        return (Join-Path $trustedCodeRoot 'Install-TestLabBaseline.ps1')
    }
    finally {
        if ($temporaryRoot -and (Test-Path -LiteralPath $temporaryRoot -PathType Container)) {
            Assert-RegularPath -Path $temporaryRoot -MustExist -Directory
            Assert-AdminSystemOnlyAcl -Path $temporaryRoot
            Remove-Item -LiteralPath $temporaryRoot -Recurse -Force -ErrorAction Stop
        }
    }
}

$root = [IO.Path]::GetFullPath($RepositoryRoot)
$protectedRoot = Join-Path $env:ProgramData 'RelayTestLab'
$transactionRoot = Join-Path $protectedRoot 'BaselineBootstrap'
$transactionPath = Join-Path $transactionRoot 'transaction.json'
$modulePath = Join-Path $PSScriptRoot 'TestLabBaselineBootstrap.psm1'
$isolationPath = Join-Path $PSScriptRoot 'TestLabVmIsolation.ps1'
$sessionCredentialPath = Join-Path $protectedRoot 'session-credentials.bin'
$runnerCredentialPath = Join-Path $protectedRoot 'runner-credentials.bin'
$isoPath = [IO.Path]::GetFullPath($WindowsIsoPath)
$trustedCodeBase = Join-Path $protectedRoot 'BootstrapCode'
$trustedCodeRoot = Join-Path $trustedCodeBase $ExpectedInstallerSha256.ToUpperInvariant()
$runningScriptPath = [IO.Path]::GetFullPath($PSCommandPath)
$expectedRunningScriptPath = Join-Path $trustedCodeRoot 'Install-TestLabBaseline.ps1'

trap {
    $failure = $_
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        try {
            $failureLog = Write-ProtectedBootstrapFailure -ProtectedRoot $protectedRoot `
                -Operation $Mode -Failure $failure
            [Console]::Error.WriteLine("Bootstrap failure log (administrator access required): $failureLog")
        }
        catch {
            [Console]::Error.WriteLine("Could not write protected bootstrap failure log: $($_.Exception.Message)")
        }
    }
    [Console]::Error.WriteLine("Bootstrap failed: $($failure.Exception.Message)")
    break
}

if ($Mode -eq 'StageAndInstall') {
    $stagedInstaller = Stage-TrustedBootstrapBundle -ExpectedInstallerHash $ExpectedInstallerSha256 `
        -RepositoryRootPath $root
    $preflightText = (& $stagedInstaller -Mode PreflightOnly -RepositoryRoot $root `
        -WindowsIsoPath $isoPath -ExpectedInstallerSha256 $ExpectedInstallerSha256 | Out-String).Trim()
    $preflight = $preflightText | ConvertFrom-Json -ErrorAction Stop
    if ($preflight.Result -cne 'PREFLIGHT_PASS' -or
        $preflight.VmName -cne $expectedVmName -or
        $preflight.VmCreated -ne $false -or
        $preflight.NetworkDisconnected -ne $true -or
        $preflight.TransactionExists -ne $false -or
        $preflight.ChangedVm -ne $false -or
        $preflight.StartedBridge -ne $false -or
        $preflight.WindowsIsoSha256 -cne $expectedIsoSha256) {
        throw 'Protected bootstrap preflight did not confirm the expected unchanged, isolated existing VM.'
    }
    Write-Output 'Protected bootstrap staged; read-only preflight passed. Starting the approved existing-VM installation.'
    & $stagedInstaller -Mode Install -RepositoryRoot $root -WindowsIsoPath $isoPath `
        -ExpectedInstallerSha256 $ExpectedInstallerSha256
    return
}

if (-not [string]::Equals($runningScriptPath, [IO.Path]::GetFullPath($expectedRunningScriptPath),
        [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The privileged installer must run from its hash-pinned, protected ProgramData staging directory.'
}
Assert-RegularPath -Path $trustedCodeBase -MustExist -Directory
Assert-AdminSystemOnlyAcl -Path $trustedCodeBase
Assert-RegularPath -Path $trustedCodeRoot -MustExist -Directory
Assert-AdminSystemOnlyAcl -Path $trustedCodeRoot
foreach ($path in @($runningScriptPath, $modulePath, $isolationPath)) {
    Assert-RegularPath -Path $path -MustExist
    Assert-AdminSystemOnlyAcl -Path $path
}
if ((Get-FileSha256 -Path $runningScriptPath) -cne $ExpectedInstallerSha256.ToUpperInvariant()) {
    throw 'The staged installer SHA-256 does not match the caller-supplied fixed hash.'
}
if ((Get-FileSha256 -Path $modulePath) -cne $expectedHelperSha256) {
    throw 'The staged bootstrap helper module does not match its reviewed SHA-256.'
}

Import-Module -Name $modulePath -Force -ErrorAction Stop
Import-Module Hyper-V -ErrorAction Stop

function Assert-Elevated {
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Install, Resume, and Rollback require a PowerShell process explicitly authorized through Windows UAC.'
    }
}

function Set-TransactionDirectoryAcl {
    param([Parameter(Mandatory = $true)][string]$Path)
    if (Test-Path -LiteralPath $Path) {
        Assert-RegularPath -Path $Path -MustExist -Directory
        Assert-AdminSystemOnlyAcl -Path $Path
        return
    }

    $security = [Security.AccessControl.DirectorySecurity]::new()
    $security.SetAccessRuleProtection($true, $false)
    $administratorsSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $systemSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $security.SetOwner($administratorsSid)
    foreach ($sid in @($administratorsSid, $systemSid)) {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new(
            $sid,
            [Security.AccessControl.FileSystemRights]::FullControl,
            [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
                [Security.AccessControl.InheritanceFlags]::ObjectInherit,
            [Security.AccessControl.PropagationFlags]::None,
            [Security.AccessControl.AccessControlType]::Allow)
        $security.AddAccessRule($rule)
    }
    [IO.Directory]::CreateDirectory($Path, $security) | Out-Null
}

function Write-Transaction {
    param([Parameter(Mandatory = $true)]$Transaction)
    $Transaction.UpdatedUtc = [DateTime]::UtcNow.ToString('o')
    $temporaryPath = $transactionPath + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    $backupPath = $transactionPath + '.' + [Guid]::NewGuid().ToString('N') + '.bak'
    try {
        $json = $Transaction | ConvertTo-Json -Depth 10
        [IO.File]::WriteAllText($temporaryPath, $json, [Text.UTF8Encoding]::new($false))
        Protect-TransactionFile -Path $temporaryPath
        if (Test-Path -LiteralPath $transactionPath -PathType Leaf) {
            [IO.File]::Replace($temporaryPath, $transactionPath, $backupPath, $true)
            [IO.File]::Delete($backupPath)
        }
        else {
            [IO.File]::Move($temporaryPath, $transactionPath)
        }
    }
    finally {
        foreach ($path in @($temporaryPath, $backupPath)) {
            if (Test-Path -LiteralPath $path -PathType Leaf) { [IO.File]::Delete($path) }
        }
    }
}

function Read-Transaction {
    Assert-RegularPath -Path $transactionPath -MustExist
    Assert-OwnerRightsAclProtection -Path $transactionPath
    $transaction = Get-Content -LiteralPath $transactionPath -Raw -ErrorAction Stop |
        ConvertFrom-Json -ErrorAction Stop
    if ($transaction.FormatVersion -ne 1 -or
        $transaction.VmName -cne $expectedVmName -or
        $transaction.VmId -notmatch '^[0-9a-fA-F-]{36}$' -or
        $transaction.Stage -notin $transactionStageNames) {
        throw 'The existing baseline transaction is invalid or unsupported.'
    }
    return $transaction
}

function Get-PinnedConfiguration {
    Assert-RegularPath -Path $protectedRoot -MustExist -Directory
    $configPath = Join-Path $protectedRoot 'config.json'
    Assert-RegularPath -Path $configPath -MustExist
    $config = Get-Content -LiteralPath $configPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    if ($config.FormatVersion -ne 1 -or
        $config.VmName -cne $expectedVmName -or
        $config.VmId -notmatch '^[0-9a-fA-F-]{36}$' -or
        -not [string]::Equals([IO.Path]::GetFullPath([string]$config.RepositoryRoot), $root,
            [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The protected supervisor configuration does not pin the expected existing VM and repository.'
    }
    foreach ($entry in @(
        @{ Name = 'TestLabBridgeStart.ps1'; Hash = [string]$config.ExpectedHashes.Start },
        @{ Name = 'TestLabVmIsolation.ps1'; Hash = [string]$config.ExpectedHashes.Isolation }
    )) {
        $path = Join-Path $protectedRoot ('eng\' + $entry.Name)
        Assert-RegularPath -Path $path -MustExist
        if ($entry.Hash -notmatch '^[0-9A-Fa-f]{64}$' -or (Get-FileSha256 -Path $path) -cne $entry.Hash.ToUpperInvariant()) {
            throw "The protected supervisor script '$($entry.Name)' does not match its pinned SHA-256."
        }
    }
    if ([string]$config.ExpectedHashes.Isolation -notmatch '^[0-9A-Fa-f]{64}$' -or
        (Get-FileSha256 -Path $isolationPath) -cne ([string]$config.ExpectedHashes.Isolation).ToUpperInvariant()) {
        throw 'The staged VM isolation verifier does not match the protected supervisor hash pin.'
    }
    return $config
}

function Get-PinnedVm {
    param([Parameter(Mandatory = $true)][Guid]$VmId)
    $vms = @(Get-VM -Id $VmId -ErrorAction Stop)
    if ($vms.Count -ne 1 -or $vms[0].Id -ne $VmId -or
        $vms[0].Name -cne $expectedVmName -or $vms[0].Generation -ne 2) {
        throw 'The exact pinned existing Generation 2 RELAY TEST LAB VM was not found.'
    }
    return $vms[0]
}

function Get-ActiveDiskChain {
    param([Parameter(Mandatory = $true)][string]$Path)
    $currentPath = [IO.Path]::GetFullPath($Path)
    $chain = [Collections.Generic.List[object]]::new()
    for ($depth = 0; $depth -lt 32; $depth++) {
        Assert-RegularPath -Path $currentPath -MustExist -MaximumFileBytes ([long]::MaxValue)
        $vhd = Get-VHD -Path $currentPath -ErrorAction Stop
        $item = Get-Item -LiteralPath $currentPath -Force -ErrorAction Stop
        $chain.Add([pscustomobject]@{
            Path = $currentPath
            ParentPath = if ([string]::IsNullOrWhiteSpace([string]$vhd.ParentPath)) {
                ''
            } else {
                [IO.Path]::GetFullPath([string]$vhd.ParentPath)
            }
            Format = [string]$vhd.VhdFormat
            SizeBytes = [long]$vhd.Size
            FileLength = [long]$item.Length
            LastWriteUtc = $item.LastWriteTimeUtc.ToString('o')
            DiskIdentifier = [string]$vhd.DiskIdentifier
        })
        if ([string]::IsNullOrWhiteSpace([string]$vhd.ParentPath)) { return $chain.ToArray() }
        $currentPath = [IO.Path]::GetFullPath([string]$vhd.ParentPath)
    }
    throw "Virtual disk chain exceeds the 32-entry limit: '$Path'."
}

function Assert-OriginalDiskChainUnchanged {
    param([Parameter(Mandatory = $true)]$Transaction)
    foreach ($savedChain in $Transaction.OriginalDiskChains) {
        $current = @(Get-ActiveDiskChain -Path ([string]$savedChain[0].Path))
        if ($current.Count -ne $savedChain.Count) {
            throw 'The preserved original VHDX chain changed length; rollback will not attach it.'
        }
        for ($index = 0; $index -lt $current.Count; $index++) {
            $saved = $savedChain[$index]
            $actual = $current[$index]
            if (-not [string]::Equals($actual.Path, [string]$saved.Path, [StringComparison]::OrdinalIgnoreCase) -or
                -not [string]::Equals($actual.ParentPath, [string]$saved.ParentPath, [StringComparison]::OrdinalIgnoreCase) -or
                $actual.Format -cne [string]$saved.Format -or
                $actual.SizeBytes -ne [long]$saved.SizeBytes -or
                $actual.FileLength -ne [long]$saved.FileLength -or
                $actual.LastWriteUtc -cne [string]$saved.LastWriteUtc -or
                $actual.DiskIdentifier -cne [string]$saved.DiskIdentifier) {
                throw "Preserved original virtual disk changed while detached: '$($saved.Path)'."
            }
        }
    }
}

function Get-OriginalBootOrderRecord {
    param([Parameter(Mandatory = $true)]$Vm)
    $firmware = Get-VMFirmware -VM $Vm -ErrorAction Stop
    if ($firmware.SecureBoot.ToString() -ne 'On' -or
        $firmware.SecureBootTemplate.ToString() -ne 'MicrosoftWindows') {
        throw 'Secure Boot must already be enabled with the Microsoft Windows template; no firmware security setting will be changed.'
    }
    $security = Get-VMSecurity -VM $Vm -ErrorAction Stop
    if (-not $security.TpmEnabled -or -not (Get-VMKeyProtector -VM $Vm -ErrorAction Stop)) {
        throw 'The existing VM TPM and key protector must both be configured; neither will be changed.'
    }
    $entries = @($firmware.BootOrder | ForEach-Object {
        if ([string]::IsNullOrWhiteSpace([string]$_.FirmwarePath)) {
            throw 'An existing UEFI boot entry has no stable firmware path; refusing to alter boot order.'
        }
        [pscustomobject]@{
            FirmwarePath = [string]$_.FirmwarePath
            BootType = [string]$_.BootType
            Description = [string]$_.Description
        }
    })
    if ($entries.Count -lt 2 -or
        @($entries | Group-Object FirmwarePath | Where-Object { $_.Count -ne 1 }).Count -gt 0) {
        throw 'The current UEFI boot order is incomplete or ambiguous.'
    }
    return $entries
}

function Restore-OriginalBootOrder {
    param([Parameter(Mandatory = $true)]$Vm, [Parameter(Mandatory = $true)]$Transaction)
    $currentEntries = @(Get-VMFirmware -VM $Vm -ErrorAction Stop).BootOrder
    $restoredOrder = [Collections.Generic.List[object]]::new()
    foreach ($saved in $Transaction.OriginalBootOrder) {
        $matches = @($currentEntries | Where-Object { $_.FirmwarePath -ceq [string]$saved.FirmwarePath })
        if ($matches.Count -ne 1) {
            throw "Cannot safely restore original UEFI boot entry '$($saved.Description)'."
        }
        $restoredOrder.Add($matches[0])
    }
    Set-VMFirmware -VM $Vm -BootOrder $restoredOrder.ToArray() -ErrorAction Stop
}

function Wait-ForVmState {
    param(
        [Parameter(Mandatory = $true)][Guid]$VmId,
        [Parameter(Mandatory = $true)][ValidateSet('Running', 'Off')][string]$State,
        [Parameter()][int]$TimeoutSeconds = 300
    )
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        $vm = Get-PinnedVm -VmId $VmId
        if ([string]$vm.State -eq $State) { return $vm }
        Start-Sleep -Seconds 2
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "VM '$expectedVmName' did not reach '$State' within $TimeoutSeconds seconds."
}

function Stop-ExistingSupervisorTask {
    param([Parameter(Mandatory = $true)][string]$TaskName)
    $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction Stop
    if ($task.State -eq 'Running') {
        Stop-ScheduledTask -TaskName $TaskName -ErrorAction Stop
        $deadline = [DateTime]::UtcNow.AddSeconds(60)
        do {
            Start-Sleep -Seconds 1
            $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction Stop
        } while ($task.State -eq 'Running' -and [DateTime]::UtcNow -lt $deadline)
        if ($task.State -eq 'Running') { throw 'The existing RELAY Test Lab supervisor task did not stop safely.' }
    }
}

function Restore-TaskRunningState {
    param([Parameter(Mandatory = $true)]$Transaction)
    if ($Transaction.SupervisorTaskWasRunning) {
        $task = Get-ScheduledTask -TaskName $expectedTaskName -ErrorAction Stop
        if ($task.State -ne 'Running') {
            Start-ScheduledTask -TaskName $expectedTaskName -ErrorAction Stop
        }
    }
}

function Stop-GuestVmSafely {
    param(
        [Parameter(Mandatory = $true)][Guid]$VmId,
        [Parameter()][switch]$AllowNewDiskPowerOff
    )
    $vm = Get-PinnedVm -VmId $VmId
    if ($vm.State -eq 'Paused') { throw 'A paused VM cannot be shut down safely; resume or inspect it before continuing.' }
    if ($vm.State -eq 'Running') {
        try {
            Stop-VM -VM $vm -Shutdown -Confirm:$false -ErrorAction Stop | Out-Null
            $null = Wait-ForVmState -VmId $VmId -State Off -TimeoutSeconds 300
        }
        catch {
            if (-not $AllowNewDiskPowerOff) { throw }
            $drives = @(Get-VMHardDiskDrive -VM (Get-PinnedVm -VmId $VmId) -ErrorAction Stop)
            $safeNewDiskOnly = $drives.Count -gt 0
            foreach ($drive in $drives) {
                $chain = @(Get-ActiveDiskChain -Path $drive.Path)
                if (-not [string]::Equals([IO.Path]::GetFullPath([string]$chain[-1].Path),
                        [IO.Path]::GetFullPath([string]$script:rollbackNewDiskPath),
                        [StringComparison]::OrdinalIgnoreCase)) {
                    $safeNewDiskOnly = $false
                    break
                }
            }
            if (-not $safeNewDiskOnly -or
                @(Get-VMNetworkAdapter -VM (Get-PinnedVm -VmId $VmId) -ErrorAction Stop |
                    Where-Object { -not [string]::IsNullOrWhiteSpace($_.SwitchName) }).Count -ne 0) {
                throw 'Forced power-off is allowed only for a disconnected VM using the transaction-owned new disk.'
            }
            Stop-VM -VM (Get-PinnedVm -VmId $VmId) -TurnOff -Confirm:$false -ErrorAction Stop | Out-Null
            $null = Wait-ForVmState -VmId $VmId -State Off -TimeoutSeconds 120
        }
    }
    elseif ($vm.State -ne 'Off') {
        throw "VM state '$($vm.State)' is not safe for this bootstrap operation."
    }
}

function ConvertTo-PlainText {
    param([Parameter(Mandatory = $true)][Security.SecureString]$SecureString)
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToGlobalAllocUnicode($SecureString)
    try {
        return [Runtime.InteropServices.Marshal]::PtrToStringUni($pointer)
    }
    finally {
        [Runtime.InteropServices.Marshal]::ZeroFreeGlobalAllocUnicode($pointer)
    }
}

function Get-TemporaryCredentialPair {
    param([Parameter(Mandatory = $true)]$Transaction)
    return (Unprotect-RelayTestLabCredential -Path $Transaction.TempSessionCredentialPath -Role Session)
}

function Get-FinalCredentialPair {
    param([Parameter(Mandatory = $true)]$Transaction)
    $session = Unprotect-RelayTestLabCredential -Path $Transaction.FinalSessionCredentialPath -Role Session
    $runner = Unprotect-RelayTestLabCredential -Path $Transaction.FinalRunnerCredentialPath -Role Runner
    return [pscustomobject]@{ Session = $session; Runner = $runner }
}

function Invoke-GuestCredentialRotation {
    param(
        [Parameter(Mandatory = $true)][System.Management.Automation.Runspaces.PSSession]$Session,
        [Parameter(Mandatory = $true)][string]$AdministratorPassword,
        [Parameter(Mandatory = $true)][string]$RunnerPassword
    )
    $lsaSource = Get-RelayTestLabLsaSecretInteropSource
    Invoke-Command -Session $Session -ErrorAction Stop -ArgumentList @(
        $expectedGuestName, $AdministratorPassword, $RunnerPassword, $lsaSource
    ) -ScriptBlock {
        param($ExpectedComputer, $AdminPassword, $StandardPassword, $LsaSource)
        $ErrorActionPreference = 'Stop'
        Set-StrictMode -Version Latest
        $computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        if ($computer.Name -cne $ExpectedComputer) {
            throw 'The PowerShell Direct session is not connected to the expected clean Test Lab guest.'
        }
        if ($AdminPassword -ceq $StandardPassword -or
            $AdminPassword.Length -lt 24 -or $StandardPassword.Length -lt 24) {
            throw 'Rotated local credentials do not meet the minimum length and separation policy.'
        }
        $adminSecure = ConvertTo-SecureString -String $AdminPassword -AsPlainText -Force
        $runnerSecure = ConvertTo-SecureString -String $StandardPassword -AsPlainText -Force
        try {
            Set-LocalUser -Name 'RelayLabAdmin' -Password $adminSecure -ErrorAction Stop
            Set-LocalUser -Name 'RelayTestRunner' -Password $runnerSecure -ErrorAction Stop
            Add-Type -TypeDefinition $LsaSource -Language CSharp -ErrorAction Stop | Out-Null
            [RelayTestLabLsaSecret]::StoreDefaultPassword($runnerSecure)
            $winlogonPath = 'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
            Set-ItemProperty -LiteralPath $winlogonPath -Name 'AutoAdminLogon' -Value '1' -Type String -ErrorAction Stop
            Set-ItemProperty -LiteralPath $winlogonPath -Name 'DefaultUserName' -Value 'RelayTestRunner' -Type String -ErrorAction Stop
            Set-ItemProperty -LiteralPath $winlogonPath -Name 'DefaultDomainName' -Value '.' -Type String -ErrorAction Stop
            $winlogon = Get-ItemProperty -LiteralPath $winlogonPath -ErrorAction Stop
            if ($winlogon.PSObject.Properties.Name -contains 'DefaultPassword') {
                Remove-ItemProperty -LiteralPath $winlogonPath -Name 'DefaultPassword' -ErrorAction Stop
            }
            $winlogon = Get-ItemProperty -LiteralPath $winlogonPath -ErrorAction Stop
            if ($winlogon.PSObject.Properties.Name -contains 'DefaultPassword') {
                throw 'The plaintext Winlogon DefaultPassword registry value could not be removed.'
            }

            $unattendPaths = @(
                'C:\Autounattend.xml',
                'C:\Unattend.xml',
                'C:\Windows\Panther\unattend.xml',
                'C:\Windows\Panther\Unattend\unattend.xml',
                'C:\Windows\Panther\UnattendGC\unattend.xml',
                'C:\Windows\System32\Sysprep\unattend.xml',
                'C:\$Windows.~BT\Sources\Panther\unattend.xml',
                'C:\$Windows.~BT\Sources\Panther\autounattend.xml'
            )
            $removed = [Collections.Generic.List[string]]::new()
            foreach ($path in $unattendPaths) {
                if (Test-Path -LiteralPath $path -PathType Leaf) {
                    Remove-Item -LiteralPath $path -Force -ErrorAction Stop
                    $removed.Add($path)
                }
            }
            $remaining = @($unattendPaths | Where-Object { Test-Path -LiteralPath $_ })
            if ($remaining.Count -gt 0) {
                throw 'One or more Windows Setup answer-file copies remain in known locations.'
            }
            $os = Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop
            $defender = Get-MpComputerStatus -ErrorAction Stop
            $runner = Get-LocalUser -Name 'RelayTestRunner' -ErrorAction Stop
            $administratorsSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
            $administrators = @(Get-LocalGroupMember -SID $administratorsSid -ErrorAction Stop |
                Where-Object { $_.SID.Value -eq $runner.SID.Value })
            if ($administrators.Count -ne 0 -or
                -not $defender.AMServiceEnabled -or
                -not $defender.AntivirusEnabled -or
                -not $defender.RealTimeProtectionEnabled) {
                throw 'The standard runner account or Microsoft Defender state failed verification.'
            }
            [pscustomobject]@{
                ComputerName = $computer.Name
                Caption = $os.Caption
                BuildNumber = [int]$os.BuildNumber
                Architecture = $os.OSArchitecture
                InstallDate = $os.InstallDate.ToUniversalTime().ToString('o')
                RunnerIsAdministrator = ($administrators.Count -gt 0)
                AMServiceEnabled = [bool]$defender.AMServiceEnabled
                AntivirusEnabled = [bool]$defender.AntivirusEnabled
                RealTimeProtectionEnabled = [bool]$defender.RealTimeProtectionEnabled
                UnattendCopiesRemoved = @($removed)
                UnattendCopiesRemaining = @($remaining)
                AutoLogonSecretStoredOutsideRegistry = $true
            }
        }
        finally {
            $adminSecure.Dispose()
            $runnerSecure.Dispose()
            $AdminPassword = $null
            $StandardPassword = $null
            $LsaSource = $null
        }
    }
}

function Connect-BaselineGuestSessions {
    param(
        [Parameter(Mandatory = $true)][Guid]$VmId,
        [Parameter(Mandatory = $true)][System.Management.Automation.PSCredential]$SessionCredential,
        [Parameter(Mandatory = $true)][System.Management.Automation.PSCredential]$RunnerCredential,
        [ValidateRange(1, 3)][int]$MaximumAttempts = 3,
        [ValidateRange(0, 30)][int]$RetryDelaySeconds = 15
    )
    for ($attempt = 1; $attempt -le $MaximumAttempts; $attempt++) {
        $session = $null
        $runnerSession = $null
        try {
            $null = Get-PinnedVm -VmId $VmId
            $vm = & $isolationPath -VmId $VmId
            if ($vm.Id -ne $VmId -or $vm.State -ne 'Running') {
                throw [Security.SecurityException]::new('The isolated Test Lab VM is not running with its pinned identity.')
            }
            $session = New-PSSession -VMId $VmId -Credential $SessionCredential -ErrorAction Stop
            $runnerSession = New-PSSession -VMId $VmId -Credential $RunnerCredential -ErrorAction Stop
            if ($session.State -ne 'Opened' -or $runnerSession.State -ne 'Opened') {
                throw 'PowerShell Direct did not return two open sessions.'
            }
            return [pscustomobject]@{ Session = $session; RunnerSession = $runnerSession }
        }
        catch {
            $failure = $_
            if ($runnerSession) { Remove-PSSession -Session $runnerSession -ErrorAction Stop }
            if ($session) { Remove-PSSession -Session $session -ErrorAction Stop }
            $cause = $failure.Exception
            while ($cause) {
                if ($cause -is [UnauthorizedAccessException] -or $cause.HResult -eq [int]0x8009030C -or
                    $cause -is [Security.SecurityException]) {
                    throw $failure
                }
                $cause = $cause.InnerException
            }
            if ($attempt -eq $MaximumAttempts) {
                throw "PowerShell Direct did not establish both sessions after $MaximumAttempts attempts. Last error: $($failure.Exception.Message)"
            }
            Start-Sleep -Seconds $RetryDelaySeconds
        }
    }
}

function Wait-BaselineRunnerLogon {
    param(
        [Parameter(Mandatory = $true)]$Session,
        [ValidateRange(1, 36)][int]$MaximumAttempts = 36,
        [ValidateRange(0, 30)][int]$RetryDelaySeconds = 5
    )
    for ($attempt = 1; $attempt -le $MaximumAttempts; $attempt++) {
        $interactiveUser = Invoke-Command -Session $Session -ErrorAction Stop -ScriptBlock {
            (Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop).UserName
        }
        if ($interactiveUser -match '\\RelayTestRunner$') { return }
        if ($attempt -lt $MaximumAttempts) { Start-Sleep -Seconds $RetryDelaySeconds }
    }
    throw 'The non-administrator RelayTestRunner desktop did not become active within the bounded wait.'
}

function Test-GuestAndVmBaseline {
    param(
        [Parameter(Mandatory = $true)][Guid]$VmId,
        [Parameter(Mandatory = $true)][System.Management.Automation.PSCredential]$SessionCredential,
        [Parameter(Mandatory = $true)][System.Management.Automation.PSCredential]$RunnerCredential,
        [Parameter(Mandatory = $true)][string]$ExpectedDiskPath
    )
    $session = $null
    $runnerSession = $null
    try {
        $vm = Get-PinnedVm -VmId $VmId
        $vm = & $isolationPath -VmId $VmId
        $firmware = Get-VMFirmware -VM $vm -ErrorAction Stop
        $security = Get-VMSecurity -VM $vm -ErrorAction Stop
        $keyProtector = Get-VMKeyProtector -VM $vm -ErrorAction Stop
        if ($firmware.SecureBoot.ToString() -ne 'On' -or
            $firmware.SecureBootTemplate.ToString() -ne 'MicrosoftWindows' -or
            -not $security.TpmEnabled -or -not $keyProtector) {
            throw 'Secure Boot, TPM, or the existing VM key protector changed during baseline installation.'
        }
        $drives = @(Get-VMHardDiskDrive -VM $vm -ErrorAction Stop)
        if ($drives.Count -ne 1 -or
            -not [string]::Equals(
                [IO.Path]::GetFullPath([string](Get-ActiveDiskChain -Path $drives[0].Path)[-1].Path),
                [IO.Path]::GetFullPath($ExpectedDiskPath), [StringComparison]::OrdinalIgnoreCase)) {
            throw 'The running VM is not attached exclusively to a checkpoint chain rooted on the new baseline disk.'
        }
        $connections = Connect-BaselineGuestSessions -VmId $VmId `
            -SessionCredential $SessionCredential -RunnerCredential $RunnerCredential
        $session = $connections.Session
        $runnerSession = $connections.RunnerSession
        Wait-BaselineRunnerLogon -Session $session
        $result = Invoke-Command -Session $session -ErrorAction Stop -ScriptBlock {
            $computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
            $os = Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop
            $defender = Get-MpComputerStatus -ErrorAction Stop
            $runner = Get-LocalUser -Name 'RelayTestRunner' -ErrorAction Stop
            $winlogon = Get-ItemProperty -LiteralPath `
                'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon' `
                -ErrorAction Stop
            $administratorsSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
            $adminMembership = @(Get-LocalGroupMember -SID $administratorsSid -ErrorAction Stop |
                Where-Object { $_.SID.Value -eq $runner.SID.Value })
            $remainingAnswers = @(
                'C:\Autounattend.xml',
                'C:\Unattend.xml',
                'C:\Windows\Panther\unattend.xml',
                'C:\Windows\Panther\Unattend\unattend.xml',
                'C:\Windows\Panther\UnattendGC\unattend.xml',
                'C:\Windows\System32\Sysprep\unattend.xml',
                'C:\$Windows.~BT\Sources\Panther\unattend.xml',
                'C:\$Windows.~BT\Sources\Panther\autounattend.xml'
            ) | Where-Object { Test-Path -LiteralPath $_ }
            [pscustomobject]@{
                ComputerName = $computer.Name
                Caption = $os.Caption
                BuildNumber = [int]$os.BuildNumber
                Architecture = $os.OSArchitecture
                InstallDate = $os.InstallDate.ToUniversalTime().ToString('o')
                InteractiveUser = $computer.UserName
                RunnerUser = $runner.Name
                RunnerIsAdministrator = ($adminMembership.Count -gt 0)
                AutoLogonEnabled = ([string]$winlogon.AutoAdminLogon -eq '1' -and
                    [string]$winlogon.DefaultUserName -ceq 'RelayTestRunner' -and
                    [string]$winlogon.DefaultDomainName -ceq '.' -and
                    -not ($winlogon.PSObject.Properties.Name -contains 'DefaultPassword'))
                AMServiceEnabled = [bool]$defender.AMServiceEnabled
                AntivirusEnabled = [bool]$defender.AntivirusEnabled
                RealTimeProtectionEnabled = [bool]$defender.RealTimeProtectionEnabled
                UnattendCopiesRemaining = @($remainingAnswers)
            }
        }
        $runnerIdentity = Invoke-Command -Session $runnerSession -ErrorAction Stop -ScriptBlock {
            $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
            $principal = [Security.Principal.WindowsPrincipal]::new($identity)
            [pscustomobject]@{
                Name = $identity.Name
                IsAdministrator = ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or
                    @($identity.Groups | Where-Object { $_.Value -eq 'S-1-5-32-544' }).Count -gt 0)
            }
        }
        if ($result.ComputerName -cne $expectedGuestName -or
            $result.Caption -notmatch 'Windows 11 Pro' -or
            $result.Architecture -notmatch '64' -or
            [int]$result.BuildNumber -lt 26200 -or
            $result.InteractiveUser -notmatch '\\RelayTestRunner$' -or
            $result.RunnerUser -cne 'RelayTestRunner' -or
            $result.RunnerIsAdministrator -or
            -not $result.AutoLogonEnabled -or
            $runnerIdentity.Name -notmatch '\\RelayTestRunner$' -or
            $runnerIdentity.IsAdministrator -or
            -not $result.AMServiceEnabled -or
            -not $result.AntivirusEnabled -or
            -not $result.RealTimeProtectionEnabled -or
            @($result.UnattendCopiesRemaining).Count -gt 0) {
            throw 'Fresh Windows, least-privilege runner, Defender, or answer-file cleanup verification failed.'
        }
        return [pscustomobject]@{
            Result = 'PASS'
            Scope = 'FreshCleanWindowsBaseline'
            CleanInstallationVerified = $true
            BaselineObservation = 'PASS'
            CheckpointRestored = $false
            VmId = [string]$VmId
            ActiveDiskPath = [string]$drives[0].Path
            NewDiskPath = [IO.Path]::GetFullPath($ExpectedDiskPath)
            GuestObservation = $result
            RunnerIdentity = $runnerIdentity
            IsolationVerified = $true
            SecureBoot = $firmware.SecureBoot.ToString()
            TpmEnabled = [bool]$security.TpmEnabled
        }
    }
    finally {
        if ($runnerSession) { Remove-PSSession -Session $runnerSession -ErrorAction Continue }
        if ($session) { Remove-PSSession -Session $session -ErrorAction Continue }
    }
}

function Set-TransactionVmMedia {
    param([Parameter(Mandatory = $true)]$Transaction)
    if (-not (Test-Path -LiteralPath $Transaction.WindowsIsoPath -PathType Leaf) -or
        (Get-FileSha256 -Path $Transaction.WindowsIsoPath) -cne $expectedIsoSha256 -or
        -not (Test-Path -LiteralPath $Transaction.AnswerIsoPath -PathType Leaf) -or
        (Get-FileSha256 -Path $Transaction.AnswerIsoPath) -cne $Transaction.AnswerIsoSha256) {
        throw 'The Windows ISO or protected answer ISO changed after transaction preparation.'
    }
    if (-not (Test-Path -LiteralPath $Transaction.NewDiskPath -PathType Leaf)) {
        $diskDirectory = Split-Path -Parent ([IO.Path]::GetFullPath($Transaction.NewDiskPath))
        $driveInfo = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($diskDirectory))
        if ($driveInfo.AvailableFreeSpace -lt 100GB) {
            throw 'Free space fell below the 100 GiB safety reserve before creating the new guest VHDX.'
        }
        New-VHD -Path $Transaction.NewDiskPath -Dynamic -SizeBytes ([long]$Transaction.NewDiskSizeBytes) `
            -ErrorAction Stop | Out-Null
    }
    $newVhd = Get-VHD -Path $Transaction.NewDiskPath -ErrorAction Stop
    if (-not [string]::IsNullOrWhiteSpace([string]$newVhd.ParentPath) -or
        [long]$newVhd.Size -lt [long]$Transaction.NewDiskSizeBytes -or
        [IO.Path]::GetExtension($newVhd.Path) -ine '.vhdx') {
        throw 'The new guest disk is not an independent dynamic VHDX with the transaction-pinned capacity.'
    }
    $vmId = [Guid]$Transaction.VmId
    $vm = Get-PinnedVm -VmId $vmId
    Stop-ExistingSupervisorTask -TaskName $expectedTaskName
    Stop-GuestVmSafely -VmId $vmId
    $vm = Get-PinnedVm -VmId $vmId
    $currentDrives = @(Get-VMHardDiskDrive -VM $vm -ErrorAction Stop)
    $currentPathIsNewDisk = $currentDrives.Count -eq 1 -and
        [string]::Equals([IO.Path]::GetFullPath($currentDrives[0].Path),
            [IO.Path]::GetFullPath($Transaction.NewDiskPath), [StringComparison]::OrdinalIgnoreCase)
    if (-not $currentPathIsNewDisk -and $currentDrives.Count -gt 0) {
        if ($currentDrives.Count -ne $Transaction.OriginalDisks.Count) {
            throw 'The VM is in an ambiguous partial-disk state; refusing to detach or replace any disk.'
        }
        for ($index = 0; $index -lt $currentDrives.Count; $index++) {
            if (-not [string]::Equals([IO.Path]::GetFullPath($currentDrives[$index].Path),
                    [IO.Path]::GetFullPath([string]$Transaction.OriginalDisks[$index].Path),
                    [StringComparison]::OrdinalIgnoreCase)) {
                throw 'The VM disk attachment changed before the preserved disk chain could be checkpointed.'
            }
            $currentChain = @(Get-ActiveDiskChain -Path $currentDrives[$index].Path)
            $savedChain = @($Transaction.OriginalDiskChains[$index])
            if ($currentChain.Count -ne $savedChain.Count) {
                throw 'The original VHDX chain changed unexpectedly during guest shutdown.'
            }
            for ($chainIndex = 0; $chainIndex -lt $currentChain.Count; $chainIndex++) {
                if (-not [string]::Equals($currentChain[$chainIndex].Path,
                        [string]$savedChain[$chainIndex].Path, [StringComparison]::OrdinalIgnoreCase) -or
                    -not [string]::Equals($currentChain[$chainIndex].ParentPath,
                        [string]$savedChain[$chainIndex].ParentPath, [StringComparison]::OrdinalIgnoreCase) -or
                    $currentChain[$chainIndex].DiskIdentifier -cne [string]$savedChain[$chainIndex].DiskIdentifier) {
                    throw 'The original VHDX parent chain changed unexpectedly during guest shutdown.'
                }
            }
            $Transaction.OriginalDiskChains[$index] = $currentChain
        }
        Write-Transaction -Transaction $Transaction
    }
    foreach ($drive in @(Get-VMHardDiskDrive -VM $vm -ErrorAction Stop)) {
        Remove-VMHardDiskDrive -VMHardDiskDrive $drive -Confirm:$false -ErrorAction Stop
    }
    Add-VMHardDiskDrive -VM $vm -Path $Transaction.NewDiskPath -ControllerType SCSI `
        -ControllerNumber ([int]$Transaction.DiskControllerNumber) `
        -ControllerLocation ([int]$Transaction.DiskControllerLocation) -ErrorAction Stop | Out-Null

    $dvd = Get-VMDvdDrive -VM $vm -ControllerNumber ([int]$Transaction.OriginalDvdControllerNumber) `
        -ControllerLocation ([int]$Transaction.OriginalDvdControllerLocation) -ErrorAction Stop
    Set-VMDvdDrive -VMDvdDrive $dvd -Path $Transaction.WindowsIsoPath -ErrorAction Stop
    $answerDvd = @(Get-VMDvdDrive -VM $vm -ErrorAction Stop |
        Where-Object { $_.ControllerNumber -eq 0 -and $_.ControllerLocation -eq [int]$Transaction.AnswerDvdLocation })
    if ($answerDvd.Count -eq 0) {
        Add-VMDvdDrive -VM $vm -ControllerNumber 0 -ControllerLocation ([int]$Transaction.AnswerDvdLocation) `
            -Path $Transaction.AnswerIsoPath -ErrorAction Stop | Out-Null
    }
    elseif ($answerDvd.Count -eq 1) {
        Set-VMDvdDrive -VMDvdDrive $answerDvd[0] -Path $Transaction.AnswerIsoPath -ErrorAction Stop
    }
    else {
        throw 'The answer DVD location is ambiguous.'
    }
    if (@(Get-VMNetworkAdapter -VM $vm -ErrorAction Stop |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_.SwitchName) }).Count -ne 0) {
        throw 'The Test Lab VM acquired a connected network adapter during bootstrap; refusing to continue.'
    }
    $windowsDvd = Get-VMDvdDrive -VM $vm -ControllerNumber ([int]$Transaction.OriginalDvdControllerNumber) `
        -ControllerLocation ([int]$Transaction.OriginalDvdControllerLocation) -ErrorAction Stop
    Set-VMFirmware -VM $vm -FirstBootDevice $windowsDvd -ErrorAction Stop
    $Transaction.Stage = 'MediaAttached'
    Write-Transaction -Transaction $Transaction
}

function Start-InstallBoot {
    param([Parameter(Mandatory = $true)]$Transaction)
    $vm = Get-PinnedVm -VmId ([Guid]$Transaction.VmId)
    if ($vm.State -eq 'Off') {
        Start-VM -VM $vm -ErrorAction Stop | Out-Null
    }
    $null = Wait-ForVmState -VmId ([Guid]$Transaction.VmId) -State Running -TimeoutSeconds 300
    $Transaction.Stage = 'Booting'
    Write-Transaction -Transaction $Transaction
}

function Start-FreshDiskBoot {
    param([Parameter(Mandatory = $true)]$Transaction)
    Stop-GuestVmSafely -VmId ([Guid]$Transaction.VmId)
    $vm = Get-PinnedVm -VmId ([Guid]$Transaction.VmId)
    $answerDvd = @(Get-VMDvdDrive -VM $vm -ErrorAction Stop |
        Where-Object { $_.ControllerNumber -eq 0 -and $_.ControllerLocation -eq [int]$Transaction.AnswerDvdLocation })
    if ($answerDvd.Count -eq 1) {
        Remove-VMDvdDrive -VMDvdDrive $answerDvd[0] -Confirm:$false -ErrorAction Stop
    }
    $windowsDvd = Get-VMDvdDrive -VM $vm -ControllerNumber ([int]$Transaction.OriginalDvdControllerNumber) `
        -ControllerLocation ([int]$Transaction.OriginalDvdControllerLocation) -ErrorAction Stop
    Set-VMDvdDrive -VMDvdDrive $windowsDvd -Path $null -ErrorAction Stop
    $disk = Get-VMHardDiskDrive -VM $vm -ErrorAction Stop |
        Where-Object { [string]::Equals([IO.Path]::GetFullPath($_.Path),
            [IO.Path]::GetFullPath($Transaction.NewDiskPath), [StringComparison]::OrdinalIgnoreCase) }
    if (@($disk).Count -ne 1) { throw 'The newly installed VHDX is not the unique attached VM disk.' }
    Set-VMFirmware -VM $vm -FirstBootDevice $disk -ErrorAction Stop
    $Transaction.Stage = 'GuestConfigured'
    Write-Transaction -Transaction $Transaction
    Start-VM -VM $vm -ErrorAction Stop | Out-Null
    $null = Wait-ForVmState -VmId ([Guid]$Transaction.VmId) -State Running -TimeoutSeconds 300
    $Transaction.Stage = 'FreshDiskBooted'
    Write-Transaction -Transaction $Transaction
}

function Rename-PreviousReadyCheckpoint {
    param([Parameter(Mandatory = $true)]$Transaction)
    foreach ($saved in $Transaction.OriginalReadyCheckpoints) {
        $checkpoint = @(Get-VMSnapshot -VM (Get-PinnedVm -VmId ([Guid]$Transaction.VmId)) -ErrorAction Stop |
            Where-Object { [string]$_.Id -ceq [string]$saved.Id })
        if ($checkpoint.Count -eq 1 -and $checkpoint[0].Name -ceq $expectedCheckpointName) {
            Rename-VMSnapshot -VMSnapshot $checkpoint[0] -NewName ([string]$saved.PreservedName) -ErrorAction Stop
        }
    }
}

function Create-And-RestoreCleanCheckpoint {
    param([Parameter(Mandatory = $true)]$Transaction)
    Stop-GuestVmSafely -VmId ([Guid]$Transaction.VmId)
    Rename-PreviousReadyCheckpoint -Transaction $Transaction
    $vm = Get-PinnedVm -VmId ([Guid]$Transaction.VmId)
    $checkpoints = @(Get-VMSnapshot -VM $vm -ErrorAction Stop |
        Where-Object {
            $_.Name -ceq $expectedCheckpointName -and
            [string]$_.Id -notin @($Transaction.OriginalSnapshotIds)
        })
    if ($checkpoints.Count -eq 0) {
        Checkpoint-VM -VM $vm -SnapshotName $expectedCheckpointName -ErrorAction Stop | Out-Null
        $checkpoints = @(Get-VMSnapshot -VM $vm -ErrorAction Stop |
            Where-Object {
                $_.Name -ceq $expectedCheckpointName -and
                [string]$_.Id -notin @($Transaction.OriginalSnapshotIds)
            })
    }
    if ($checkpoints.Count -ne 1 -or $checkpoints[0].State -ne 'Off') {
        throw 'The new clean baseline checkpoint is missing, ambiguous, or not an offline checkpoint.'
    }
    $Transaction.CleanCheckpointId = [string]$checkpoints[0].Id
    $Transaction.Stage = 'CheckpointCreated'
    Write-Transaction -Transaction $Transaction

    Restore-VMSnapshot -VMSnapshot $checkpoints[0] -Confirm:$false -ErrorAction Stop
    $vm = Get-PinnedVm -VmId ([Guid]$Transaction.VmId)
    if ($vm.State -ne 'Off') {
        throw 'Restoring the newly-created clean checkpoint unexpectedly resumed the VM.'
    }
    Start-VM -VM $vm -ErrorAction Stop | Out-Null
    $null = Wait-ForVmState -VmId ([Guid]$Transaction.VmId) -State Running -TimeoutSeconds 300
    $Transaction.Stage = 'CheckpointRestored'
    Write-Transaction -Transaction $Transaction
}

function Restore-CredentialFileFromBackup {
    param(
        [Parameter(Mandatory = $true)][string]$BackupPath,
        [Parameter(Mandatory = $true)][string]$TargetPath,
        [Parameter(Mandatory = $true)][string]$ExpectedSha256
    )
    Assert-RegularPath -Path $BackupPath -MustExist
    if ($ExpectedSha256 -notmatch '^[0-9A-Fa-f]{64}$' -or
        (Get-FileSha256 -Path $BackupPath) -cne $ExpectedSha256.ToUpperInvariant()) {
        throw 'A byte-for-byte protected backup of the original guest credential failed verification.'
    }
    $targetDirectory = Split-Path -Parent ([IO.Path]::GetFullPath($TargetPath))
    Assert-RegularPath -Path $targetDirectory -MustExist -Directory
    $temporaryPath = $TargetPath + '.' + [Guid]::NewGuid().ToString('N') + '.restore'
    $replacedTargetBackupPath = $TargetPath + '.' + [Guid]::NewGuid().ToString('N') + '.bak'
    $bytes = $null
    try {
        $bytes = [IO.File]::ReadAllBytes($BackupPath)
        [IO.File]::WriteAllBytes($temporaryPath, $bytes)
        if (Test-Path -LiteralPath $TargetPath -PathType Leaf) {
            [IO.File]::Replace($temporaryPath, $TargetPath, $replacedTargetBackupPath, $true)
            [IO.File]::Delete($replacedTargetBackupPath)
        }
        else {
            [IO.File]::Move($temporaryPath, $TargetPath)
        }
        if ((Get-FileSha256 -Path $TargetPath) -cne $ExpectedSha256.ToUpperInvariant()) {
            throw 'The restored DPAPI credential file did not match its saved original hash.'
        }
    }
    finally {
        if ($bytes) { [Array]::Clear($bytes, 0, $bytes.Length) }
        foreach ($path in @($temporaryPath, $replacedTargetBackupPath)) {
            if (Test-Path -LiteralPath $path -PathType Leaf) { [IO.File]::Delete($path) }
        }
    }
}

function Restore-OriginalVmConfiguration {
    param([Parameter(Mandatory = $true)]$Transaction)
    $vmId = [Guid]$Transaction.VmId
    Stop-ExistingSupervisorTask -TaskName $expectedTaskName
    $script:rollbackNewDiskPath = [string]$Transaction.NewDiskPath
    try { Stop-GuestVmSafely -VmId $vmId -AllowNewDiskPowerOff }
    finally { $script:rollbackNewDiskPath = $null }
    Assert-OriginalDiskChainUnchanged -Transaction $Transaction
    $vm = Get-PinnedVm -VmId $vmId
    foreach ($drive in @(Get-VMHardDiskDrive -VM $vm -ErrorAction Stop)) {
        Remove-VMHardDiskDrive -VMHardDiskDrive $drive -Confirm:$false -ErrorAction Stop
    }
    $newAnswerDvd = @(Get-VMDvdDrive -VM $vm -ErrorAction Stop |
        Where-Object { $_.ControllerNumber -eq 0 -and $_.ControllerLocation -eq [int]$Transaction.AnswerDvdLocation })
    if ($newAnswerDvd.Count -eq 1) {
        Remove-VMDvdDrive -VMDvdDrive $newAnswerDvd[0] -Confirm:$false -ErrorAction Stop
    }
    $originalDvd = Get-VMDvdDrive -VM $vm -ControllerNumber ([int]$Transaction.OriginalDvdControllerNumber) `
        -ControllerLocation ([int]$Transaction.OriginalDvdControllerLocation) -ErrorAction Stop
    Set-VMDvdDrive -VMDvdDrive $originalDvd -Path $Transaction.OriginalDvdPath -ErrorAction Stop
    foreach ($drive in $Transaction.OriginalDisks) {
        Add-VMHardDiskDrive -VM $vm -Path ([string]$drive.Path) `
            -ControllerType ([string]$drive.ControllerType) `
            -ControllerNumber ([int]$drive.ControllerNumber) `
            -ControllerLocation ([int]$drive.ControllerLocation) -ErrorAction Stop | Out-Null
    }

    if ($Transaction.CleanCheckpointId) {
        $newCheckpoint = @(Get-VMSnapshot -VM $vm -ErrorAction Stop |
            Where-Object { [string]$_.Id -ceq [string]$Transaction.CleanCheckpointId })
        if ($newCheckpoint.Count -eq 1 -and $newCheckpoint[0].Name -ceq $expectedCheckpointName) {
            $preservedName = 'RELAY LAB READY - NEW BASELINE ' + ([string]$Transaction.CleanCheckpointId).Substring(0, 8)
            Rename-VMSnapshot -VMSnapshot $newCheckpoint[0] -NewName $preservedName -ErrorAction Stop
        }
    }
    foreach ($saved in $Transaction.OriginalReadyCheckpoints) {
        $checkpoint = @(Get-VMSnapshot -VM $vm -ErrorAction Stop |
            Where-Object { [string]$_.Id -ceq [string]$saved.Id })
        if ($checkpoint.Count -eq 1 -and $checkpoint[0].Name -cne [string]$saved.Name) {
            Rename-VMSnapshot -VMSnapshot $checkpoint[0] -NewName ([string]$saved.Name) -ErrorAction Stop
        }
    }
    Restore-OriginalBootOrder -Vm $vm -Transaction $Transaction
    Restore-CredentialFileFromBackup -BackupPath $Transaction.OriginalSessionCredentialBackupPath `
        -TargetPath $sessionCredentialPath -ExpectedSha256 $Transaction.OriginalSessionCredentialSha256
    Restore-CredentialFileFromBackup -BackupPath $Transaction.OriginalRunnerCredentialBackupPath `
        -TargetPath $runnerCredentialPath -ExpectedSha256 $Transaction.OriginalRunnerCredentialSha256
    if ($Transaction.OriginalVmWasRunning) {
        Start-VM -VM $vm -ErrorAction Stop | Out-Null
        $null = Wait-ForVmState -VmId $vmId -State Running -TimeoutSeconds 300
    }
    if ($Transaction.SupervisorTaskWasRunning) {
        Start-ScheduledTask -TaskName $expectedTaskName -ErrorAction Stop
    }
    $Transaction.Stage = 'RolledBack'
    Write-Transaction -Transaction $Transaction
    Remove-TransactionBootstrapSecrets -Transaction $Transaction
}

function Remove-TransactionBootstrapSecrets {
    param([Parameter(Mandatory = $true)]$Transaction)
    foreach ($path in @(
        (Join-Path $transactionRoot 'Autounattend.xml'),
        [string]$Transaction.AnswerIsoPath,
        [string]$Transaction.TempSessionCredentialPath,
        [string]$Transaction.FinalSessionCredentialPath,
        [string]$Transaction.FinalRunnerCredentialPath
    )) {
        if ($path -and (Test-Path -LiteralPath $path -PathType Leaf)) {
            [IO.File]::Delete([IO.Path]::GetFullPath($path))
        }
    }
}

function Get-ApprovedWindowsImage {
    param([Parameter(Mandatory = $true)][string]$Path)
    $image = Get-DiskImage -ImagePath $Path -ErrorAction Stop
    if ($image.Attached) {
        throw 'The Windows ISO is already mounted; refusing to alter a mount owned by another operation.'
    }
    $mounted = $false
    try {
        $image = Mount-DiskImage -ImagePath $Path -Access ReadOnly -PassThru -ErrorAction Stop
        $mounted = $true
        $volumes = @($image | Get-Volume -ErrorAction Stop)
        if ($volumes.Count -ne 1 -or -not $volumes[0].DriveLetter) {
            throw 'The mounted Windows ISO does not expose exactly one readable drive letter.'
        }
        $sourceDirectory = '{0}:\sources' -f $volumes[0].DriveLetter
        $images = @(@('install.wim', 'install.esd') | ForEach-Object {
            $candidate = Join-Path $sourceDirectory $_
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { $candidate }
        })
        if ($images.Count -ne 1) {
            throw 'The approved Windows ISO must contain exactly one install.wim or install.esd.'
        }
        return (Get-WindowsImage -ImagePath $images[0] -Index 5 -ErrorAction Stop)
    }
    finally {
        if ($mounted) {
            Dismount-DiskImage -ImagePath $Path -ErrorAction Stop | Out-Null
        }
    }
}

function Get-InitialTransaction {
    param([Parameter(Mandatory = $true)]$Configuration)
    Assert-RegularPath -Path $isoPath -MustExist
    if ((Get-FileSha256 -Path $isoPath) -cne $expectedIsoSha256) {
        throw "The Windows installation ISO SHA-256 does not match the previously approved image: '$isoPath'."
    }
    $windowsImage = Get-ApprovedWindowsImage -Path $isoPath
    if ($windowsImage.EditionId -cne 'Professional' -or
        $windowsImage.Architecture -notin @(9, '9', 'amd64', 'x64') -or
        $windowsImage.ImageName -notmatch 'Windows 11 Pro') {
        throw 'Windows ISO index 5 is not the approved Windows 11 Pro x64 image.'
    }
    $vm = Get-PinnedVm -VmId ([Guid]$Configuration.VmId)
    if ($vm.State -ne 'Running') {
        throw 'The existing RELAY TEST LAB VM must be running before bootstrap preflight.'
    }
    $vm = & $isolationPath -VmId $vm.Id
    $firmware = Get-VMFirmware -VM $vm -ErrorAction Stop
    if ($firmware.SecureBoot.ToString() -ne 'On' -or
        $firmware.SecureBootTemplate.ToString() -ne 'MicrosoftWindows') {
        throw 'Secure Boot is not in the expected enabled Windows state.'
    }
    $security = Get-VMSecurity -VM $vm -ErrorAction Stop
    if (-not $security.TpmEnabled -or -not (Get-VMKeyProtector -VM $vm -ErrorAction Stop)) {
        throw 'The existing TPM/key protector must remain enabled for this bootstrap.'
    }
    $disks = @(Get-VMHardDiskDrive -VM $vm -ErrorAction Stop)
    if ($disks.Count -ne 1) {
        throw 'The approved bootstrap requires exactly one existing guest disk chain to preserve and detach.'
    }
    $existingVhd = Get-VHD -Path $disks[0].Path -ErrorAction Stop
    if ($existingVhd.Size -lt 64GB) { throw 'The existing guest disk capacity is unexpectedly small.' }
    $dvds = @(Get-VMDvdDrive -VM $vm -ErrorAction Stop)
    if ($dvds.Count -ne 1 -or -not [string]::IsNullOrWhiteSpace([string]$dvds[0].Path)) {
        throw 'The VM must have exactly one empty DVD drive before this operation.'
    }
    $task = Get-ScheduledTask -TaskName $expectedTaskName -ErrorAction Stop
    if (-not $task.Settings.Enabled -or
        $task.Principal.RunLevel -ne 'Limited' -or
        $task.Principal.UserId -notmatch '(^|\\)RelayTestLabSvc$') {
        throw 'The protected Bridge supervisor task is not in its expected enabled, limited-principal state.'
    }
    if (Get-Command Rename-VMSnapshot -ErrorAction SilentlyContinue) {
        $null = Get-Command Rename-VMSnapshot -ErrorAction Stop
    }
    else { throw 'Rename-VMSnapshot is unavailable; old checkpoints cannot be preserved unambiguously.' }
    $ready = @(Get-VMSnapshot -VM $vm -ErrorAction Stop | Where-Object { $_.Name -ceq $expectedCheckpointName })
    if ($ready.Count -ne 1) { throw "Expected exactly one existing '$expectedCheckpointName' checkpoint to preserve." }
    foreach ($credentialPath in @($sessionCredentialPath, $runnerCredentialPath)) {
        Assert-RegularPath -Path $credentialPath -MustExist
        if ((Get-Item -LiteralPath $credentialPath -Force -ErrorAction Stop).Length -gt 16KB) {
            throw 'An existing protected guest credential exceeds the validated size limit.'
        }
    }

    $isoDrive = [IO.Path]::GetPathRoot($transactionRoot)
    $driveInfo = [IO.DriveInfo]::new($isoDrive)
    if ($driveInfo.AvailableFreeSpace -lt 100GB) {
        throw 'At least 100 GiB free space is required for the fresh Windows baseline and clean rollback separation.'
    }
    $newDisk = Join-Path $transactionRoot ('RELAY-TEST-LAB-clean-' + $vm.Id.ToString('N') + '.vhdx')
    if (Test-Path -LiteralPath $newDisk) {
        throw 'The new baseline VHDX already exists; use Resume or Rollback rather than overwriting it.'
    }
    $bootOrder = Get-OriginalBootOrderRecord -Vm $vm
    $snapshotRecords = @($ready | ForEach-Object {
        [pscustomobject]@{
            Id = [string]$_.Id
            Name = [string]$_.Name
            PreservedName = 'RELAY LAB READY - ORIGINAL ' + ([string]$_.Id).Substring(0, 8)
        }
    })
    $answerLocation = 2
    if (@($dvds | Where-Object { $_.ControllerNumber -eq 0 -and $_.ControllerLocation -eq $answerLocation }).Count -gt 0) {
        throw 'The reserved answer DVD location is already occupied.'
    }
    return [pscustomobject]@{
        FormatVersion = 1
        VmName = $expectedVmName
        VmId = [string]$vm.Id
        RepositoryRoot = $root
        Stage = 'Prepared'
        StartedUtc = [DateTime]::UtcNow.ToString('o')
        UpdatedUtc = [DateTime]::UtcNow.ToString('o')
        WindowsIsoPath = $isoPath
        WindowsIsoSha256 = $expectedIsoSha256
        AnswerIsoPath = Join-Path $transactionRoot 'answer.iso'
        AnswerIsoSha256 = ''
        NewDiskPath = $newDisk
        NewDiskSizeBytes = [Math]::Max([long]256GB, [long]$existingVhd.Size)
        DiskControllerNumber = [int]$disks[0].ControllerNumber
        DiskControllerLocation = [int]$disks[0].ControllerLocation
        OriginalDisks = @($disks | ForEach-Object {
            [pscustomobject]@{
                Path = [string]$_.Path
                ControllerType = [string]$_.ControllerType
                ControllerNumber = [int]$_.ControllerNumber
                ControllerLocation = [int]$_.ControllerLocation
            }
        })
        OriginalDiskChains = @($disks | ForEach-Object {
            ,(Get-ActiveDiskChain -Path $_.Path)
        })
        OriginalDvdControllerNumber = [int]$dvds[0].ControllerNumber
        OriginalDvdControllerLocation = [int]$dvds[0].ControllerLocation
        OriginalDvdPath = [string]$dvds[0].Path
        AnswerDvdLocation = $answerLocation
        OriginalBootOrder = $bootOrder
        OriginalReadyCheckpoints = $snapshotRecords
        OriginalSnapshotIds = @((Get-VMSnapshot -VM $vm -ErrorAction Stop | ForEach-Object { [string]$_.Id }))
        OriginalVmWasRunning = ($vm.State -eq 'Running')
        SupervisorTaskWasRunning = ($task.State -eq 'Running')
        SupervisorTaskWasEnabled = [bool]$task.Settings.Enabled
        TempSessionCredentialPath = Join-Path $transactionRoot 'temporary-session.bin'
        FinalSessionCredentialPath = Join-Path $transactionRoot 'final-session.bin'
        FinalRunnerCredentialPath = Join-Path $transactionRoot 'final-runner.bin'
        OriginalSessionCredentialBackupPath = Join-Path $transactionRoot 'original-session.bin'
        OriginalRunnerCredentialBackupPath = Join-Path $transactionRoot 'original-runner.bin'
        OriginalSessionCredentialSha256 = Get-FileSha256 -Path $sessionCredentialPath
        OriginalRunnerCredentialSha256 = Get-FileSha256 -Path $runnerCredentialPath
        CredentialRotationStarted = $false
        BootstrapLoginAttempts = 0
        CleanCheckpointId = ''
        BaselineVerification = $null
    }
}

function Initialize-Transaction {
    param([Parameter(Mandatory = $true)]$Configuration)
    if (Test-Path -LiteralPath $transactionRoot) {
        throw 'A bootstrap transaction directory already exists; inspect it with Resume or Rollback.'
    }
    $transaction = Get-InitialTransaction -Configuration $Configuration
    Set-TransactionDirectoryAcl -Path $transactionRoot
    try {
        [IO.File]::Copy($sessionCredentialPath, $transaction.OriginalSessionCredentialBackupPath, $false)
        [IO.File]::Copy($runnerCredentialPath, $transaction.OriginalRunnerCredentialBackupPath, $false)
        Protect-TransactionFile -Path $transaction.OriginalSessionCredentialBackupPath
        Protect-TransactionFile -Path $transaction.OriginalRunnerCredentialBackupPath
        if ((Get-FileSha256 -Path $transaction.OriginalSessionCredentialBackupPath) -cne
                $transaction.OriginalSessionCredentialSha256 -or
            (Get-FileSha256 -Path $transaction.OriginalRunnerCredentialBackupPath) -cne
                $transaction.OriginalRunnerCredentialSha256) {
            throw 'A protected backup copy of the original guest credentials failed SHA-256 verification.'
        }
    }
    catch {
        if (Test-Path -LiteralPath $transactionRoot -PathType Container) {
            Remove-Item -LiteralPath $transactionRoot -Recurse -Force -ErrorAction Stop
        }
        throw
    }
    $temporaryAdmin = $null
    $finalAdmin = $null
    $finalRunner = $null
    try {
        $temporaryAdminPassword = New-RelayTestLabPassword
        $temporaryRunnerPassword = New-RelayTestLabPassword
        $finalAdminPassword = New-RelayTestLabPassword
        $finalRunnerPassword = New-RelayTestLabPassword
        while ($temporaryAdminPassword -ceq $finalAdminPassword) { $finalAdminPassword = New-RelayTestLabPassword }
        while ($temporaryRunnerPassword -ceq $finalRunnerPassword) { $finalRunnerPassword = New-RelayTestLabPassword }
        $temporaryAdmin = [System.Management.Automation.PSCredential]::new(
            "$expectedGuestName\RelayLabAdmin",
            (ConvertTo-SecureString -String $temporaryAdminPassword -AsPlainText -Force))
        $finalAdmin = [System.Management.Automation.PSCredential]::new(
            "$expectedGuestName\RelayLabAdmin",
            (ConvertTo-SecureString -String $finalAdminPassword -AsPlainText -Force))
        $finalRunner = [System.Management.Automation.PSCredential]::new(
            "$expectedGuestName\RelayTestRunner",
            (ConvertTo-SecureString -String $finalRunnerPassword -AsPlainText -Force))
    }
    catch {
        foreach ($credential in @($temporaryAdmin, $finalAdmin, $finalRunner)) {
            if ($credential -and $credential.Password) { $credential.Password.Dispose() }
        }
        if (Test-Path -LiteralPath $transactionRoot -PathType Container) {
            Remove-Item -LiteralPath $transactionRoot -Recurse -Force -ErrorAction Stop
        }
        throw
    }
    $xmlPath = Join-Path $transactionRoot 'Autounattend.xml'
    try {
        Protect-RelayTestLabCredential -Credential $temporaryAdmin `
            -Path $transaction.TempSessionCredentialPath -Role Session
        Protect-RelayTestLabCredential -Credential $finalAdmin `
            -Path $transaction.FinalSessionCredentialPath -Role Session
        Protect-RelayTestLabCredential -Credential $finalRunner `
            -Path $transaction.FinalRunnerCredentialPath -Role Runner
        $xml = New-RelayTestLabUnattendXml -AdministratorPassword $temporaryAdminPassword `
            -RunnerPassword $temporaryRunnerPassword
        [IO.File]::WriteAllText($xmlPath, $xml, [Text.UTF8Encoding]::new($false))
        Protect-TransactionFile -Path $xmlPath
        if ((Get-Content -LiteralPath $xmlPath -Raw -ErrorAction Stop).Contains($temporaryAdminPassword) -or
            (Get-Content -LiteralPath $xmlPath -Raw -ErrorAction Stop).Contains($temporaryRunnerPassword)) {
            throw 'The unattended XML unexpectedly contains a plain-text temporary credential.'
        }
        New-RelayTestLabUnattendIso -XmlPath $xmlPath -IsoPath $transaction.AnswerIsoPath | Out-Null
        Protect-TransactionFile -Path $transaction.AnswerIsoPath
        $transaction.AnswerIsoSha256 = Get-FileSha256 -Path $transaction.AnswerIsoPath
        $transaction.TempSessionCredentialPath = [IO.Path]::GetFullPath($transaction.TempSessionCredentialPath)
        $transaction.FinalSessionCredentialPath = [IO.Path]::GetFullPath($transaction.FinalSessionCredentialPath)
        $transaction.FinalRunnerCredentialPath = [IO.Path]::GetFullPath($transaction.FinalRunnerCredentialPath)
        Write-Transaction -Transaction $transaction
    }
    catch {
        if (-not (Test-Path -LiteralPath $transactionPath -PathType Leaf) -and
            (Test-Path -LiteralPath $transactionRoot -PathType Container)) {
            Remove-Item -LiteralPath $transactionRoot -Recurse -Force -ErrorAction Stop
        }
        throw
    }
    finally {
        foreach ($credential in @($temporaryAdmin, $finalAdmin, $finalRunner)) {
            if ($credential -and $credential.Password) { $credential.Password.Dispose() }
        }
        $temporaryAdminPassword = $null
        $temporaryRunnerPassword = $null
        $finalAdminPassword = $null
        $finalRunnerPassword = $null
        $xml = $null
        if (Test-Path -LiteralPath $xmlPath -PathType Leaf) { [IO.File]::Delete($xmlPath) }
    }
    return $transaction
}

function New-CleanBaselineManifest {
    param([Parameter(Mandatory = $true)]$Transaction)

    $verification = $Transaction.BaselineVerification
    $checkpointId = [Guid]::Empty
    if (-not $verification -or
        -not $verification.CleanInstallationVerified -or
        -not $verification.CheckpointRestored -or
        -not $verification.IsolationVerified -or
        [string]$verification.VmId -cne [string]$Transaction.VmId -or
        -not [Guid]::TryParse([string]$Transaction.CleanCheckpointId, [ref]$checkpointId) -or
        $checkpointId -eq [Guid]::Empty -or
        [string]$Transaction.WindowsIsoSha256 -cne $expectedIsoSha256 -or
        -not [string]::Equals([IO.Path]::GetFullPath([string]$verification.NewDiskPath),
            [IO.Path]::GetFullPath([string]$Transaction.NewDiskPath), [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The verified clean-baseline observation does not match the bootstrap transaction.'
    }

    $vm = Get-PinnedVm -VmId ([Guid]$Transaction.VmId)
    $checkpoints = @(Get-VMSnapshot -VM $vm -ErrorAction Stop |
        Where-Object { $_.Id -eq $checkpointId })
    if ($checkpoints.Count -ne 1 -or $checkpoints[0].State -ne 'Off') {
        throw 'The transaction-owned offline clean checkpoint is no longer available.'
    }
    $drives = @(Get-VMHardDiskDrive -VMSnapshot $checkpoints[0] -ErrorAction Stop)
    if ($drives.Count -ne 1 -or
        -not [string]::Equals(
            [IO.Path]::GetFullPath([string](Get-ActiveDiskChain -Path $drives[0].Path)[-1].Path),
            [IO.Path]::GetFullPath([string]$Transaction.NewDiskPath), [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The clean checkpoint is not rooted exclusively on the transaction-owned baseline disk.'
    }

    $manifest = $verification.PSObject.Copy()
    $manifest | Add-Member -NotePropertyName 'CheckpointId' -NotePropertyValue ([string]$checkpointId)
    $manifest | Add-Member -NotePropertyName 'WindowsIsoSha256' -NotePropertyValue $expectedIsoSha256
    $manifest | Add-Member -NotePropertyName 'BootstrapStartedUtc' -NotePropertyValue $Transaction.StartedUtc
    return $manifest
}

function Get-BootstrapLoginCandidates {
    param(
        [Parameter(Mandatory = $true)]$Transaction,
        [Parameter(Mandatory = $true)][System.Management.Automation.PSCredential]$TemporaryCredential,
        [Parameter(Mandatory = $true)][System.Management.Automation.PSCredential]$FinalCredential
    )
    if (-not $Transaction.PSObject.Properties['CredentialRotationStarted'] -or
        $Transaction.CredentialRotationStarted -isnot [bool]) {
        throw 'The bootstrap transaction lacks a trustworthy credential-rotation state; automatic login is disabled.'
    }
    if ($Transaction.CredentialRotationStarted) {
        return @($FinalCredential, $TemporaryCredential)
    }
    return @($TemporaryCredential)
}

function Assert-BootstrapSetupVmSafety {
    param([Parameter(Mandatory = $true)]$Transaction)

    $vm = Get-PinnedVm -VmId ([Guid]$Transaction.VmId)
    if ($vm.State -ne 'Running') {
        throw "The Windows Setup VM stopped unexpectedly in state '$($vm.State)'."
    }
    if (@(Get-VMNetworkAdapter -VM $vm -ErrorAction Stop |
            Where-Object { -not [string]::IsNullOrWhiteSpace($_.SwitchName) }).Count -gt 0) {
        throw 'The Windows Setup VM is no longer network-isolated.'
    }
    $firmware = Get-VMFirmware -VM $vm -ErrorAction Stop
    $security = Get-VMSecurity -VM $vm -ErrorAction Stop
    if ($firmware.SecureBoot.ToString() -ne 'On' -or
        $firmware.SecureBootTemplate.ToString() -ne 'MicrosoftWindows' -or
        -not $security.TpmEnabled -or -not (Get-VMKeyProtector -VM $vm -ErrorAction Stop)) {
        throw 'The Windows Setup VM no longer has the required Secure Boot, TPM, and key protector.'
    }
    $drives = @(Get-VMHardDiskDrive -VM $vm -ErrorAction Stop)
    if ($drives.Count -ne 1 -or
        -not [string]::Equals([IO.Path]::GetFullPath([string]$drives[0].Path),
            [IO.Path]::GetFullPath([string]$Transaction.NewDiskPath), [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The Windows Setup VM no longer uses only its transaction-owned new disk.'
    }
    $dvdPaths = @(Get-VMDvdDrive -VM $vm -ErrorAction Stop |
        Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_.Path) } |
        ForEach-Object { [IO.Path]::GetFullPath([string]$_.Path) })
    $expectedMedia = @([IO.Path]::GetFullPath([string]$Transaction.WindowsIsoPath),
        [IO.Path]::GetFullPath([string]$Transaction.AnswerIsoPath))
    if ($dvdPaths.Count -ne 2 -or
        @($expectedMedia | Where-Object {
            $expected = $_
            @($dvdPaths | Where-Object {
                [string]::Equals($_, $expected, [StringComparison]::OrdinalIgnoreCase)
            }).Count -ne 1
        }).Count -gt 0) {
        throw 'The Windows Setup VM no longer has exactly its approved installation and answer media.'
    }
}

function Wait-BootstrapSetupSession {
    param(
        [Parameter(Mandatory = $true)]$Transaction,
        [Parameter(Mandatory = $true)][System.Management.Automation.PSCredential]$TemporaryCredential,
        [Parameter(Mandatory = $true)][System.Management.Automation.PSCredential]$FinalCredential,
        [ValidateRange(0, 1800)][int]$RetryDelaySeconds = 1800
    )
    if (-not $Transaction.PSObject.Properties['BootstrapLoginAttempts'] -or
        ($Transaction.BootstrapLoginAttempts -isnot [int] -and
            $Transaction.BootstrapLoginAttempts -isnot [long]) -or
        $Transaction.BootstrapLoginAttempts -lt 0 -or $Transaction.BootstrapLoginAttempts -gt 3) {
        throw 'The bootstrap transaction lacks a valid persistent login-attempt count.'
    }
    $lastError = $null
    while ($Transaction.BootstrapLoginAttempts -lt 3) {
        foreach ($credential in @(Get-BootstrapLoginCandidates -Transaction $Transaction `
                -TemporaryCredential $TemporaryCredential -FinalCredential $FinalCredential)) {
            if ($Transaction.BootstrapLoginAttempts -ge 3) { break }
            Assert-BootstrapSetupVmSafety -Transaction $Transaction
            $Transaction.BootstrapLoginAttempts++
            Write-Transaction -Transaction $Transaction
            try {
                $session = New-PSSession -VMId ([Guid]$Transaction.VmId) -Credential $credential -ErrorAction Stop
            }
            catch {
                $lastError = $_
                if ($Transaction.BootstrapLoginAttempts -lt 3) {
                    Start-Sleep -Seconds $RetryDelaySeconds
                }
                continue
            }
            try {
                if (-not $session -or $session.State -ne 'Opened') {
                    throw 'PowerShell Direct did not return an open Windows Setup session.'
                }
                $Transaction.BootstrapLoginAttempts = 0
                Write-Transaction -Transaction $Transaction
                return $session
            }
            catch {
                if ($session) { Remove-PSSession -Session $session -ErrorAction Stop }
                throw
            }
        }
    }
    $message = if ($lastError) { $lastError.Exception.Message } else { 'The persistent login budget is exhausted.' }
    throw "Windows Setup did not establish PowerShell Direct within the three-attempt safety limit. Last error: $message"
}

function Complete-Transaction {
    param([Parameter(Mandatory = $true)]$Transaction)
    if ($Transaction.Stage -in @('Prepared', 'MediaAttached')) {
        Set-TransactionVmMedia -Transaction $Transaction
    }
    if ($Transaction.Stage -eq 'MediaAttached') {
        Start-InstallBoot -Transaction $Transaction
    }

    if ($Transaction.Stage -eq 'Booting') {
        $finalPair = Get-FinalCredentialPair -Transaction $Transaction
        $tempPair = Get-TemporaryCredentialPair -Transaction $Transaction
        $session = $null
        try {
            $session = Wait-BootstrapSetupSession -Transaction $Transaction `
                -TemporaryCredential $tempPair -FinalCredential $finalPair.Session
            if (-not $Transaction.CredentialRotationStarted) {
                $Transaction.CredentialRotationStarted = $true
                Write-Transaction -Transaction $Transaction
            }
            $adminPassword = ConvertTo-PlainText -SecureString $finalPair.Session.Password
            $runnerPassword = ConvertTo-PlainText -SecureString $finalPair.Runner.Password
            $verification = Invoke-GuestCredentialRotation -Session $session `
                -AdministratorPassword $adminPassword -RunnerPassword $runnerPassword
            $adminPassword = $null
            $runnerPassword = $null
            if ($verification.ComputerName -cne $expectedGuestName -or
                [int]$verification.BuildNumber -lt 26200 -or
                -not $verification.AMServiceEnabled -or
                -not $verification.AntivirusEnabled -or
                -not $verification.RealTimeProtectionEnabled -or
                @($verification.UnattendCopiesRemaining).Count -gt 0) {
                throw 'The immediate post-install guest credential rotation or Defender verification failed.'
            }
            Protect-RelayTestLabCredential -Credential $finalPair.Session `
                -Path $sessionCredentialPath -Role Session -Overwrite
            Protect-RelayTestLabCredential -Credential $finalPair.Runner `
                -Path $runnerCredentialPath -Role Runner -Overwrite
            $Transaction.BaselineVerification = $verification
            $Transaction.Stage = 'CredentialsRotated'
            Write-Transaction -Transaction $Transaction
        }
        finally {
            if ($session) { Remove-PSSession -Session $session -ErrorAction Continue }
            $finalPair.Session.Password.Dispose()
            $finalPair.Runner.Password.Dispose()
            $tempPair.Password.Dispose()
        }
    }

    if ($Transaction.Stage -eq 'CredentialsRotated') {
        Start-FreshDiskBoot -Transaction $Transaction
    }
    if ($Transaction.Stage -eq 'GuestConfigured') {
        $vm = Get-PinnedVm -VmId ([Guid]$Transaction.VmId)
        if ($vm.State -eq 'Off') {
            Start-VM -VM $vm -ErrorAction Stop | Out-Null
            $null = Wait-ForVmState -VmId ([Guid]$Transaction.VmId) -State Running -TimeoutSeconds 300
        }
        $Transaction.Stage = 'FreshDiskBooted'
        Write-Transaction -Transaction $Transaction
    }

    if ($Transaction.Stage -eq 'FreshDiskBooted') {
        $finalPair = Get-FinalCredentialPair -Transaction $Transaction
        try {
            $verification = Test-GuestAndVmBaseline -VmId ([Guid]$Transaction.VmId) `
                -SessionCredential $finalPair.Session -RunnerCredential $finalPair.Runner `
                -ExpectedDiskPath $Transaction.NewDiskPath
            $Transaction.BaselineVerification = $verification
            Create-And-RestoreCleanCheckpoint -Transaction $Transaction
        }
        finally {
            $finalPair.Session.Password.Dispose()
            $finalPair.Runner.Password.Dispose()
        }
    }

    if ($Transaction.Stage -eq 'CheckpointCreated') {
        $checkpoint = @(Get-VMSnapshot -VM (Get-PinnedVm -VmId ([Guid]$Transaction.VmId)) -ErrorAction Stop |
            Where-Object { [string]$_.Id -ceq [string]$Transaction.CleanCheckpointId })
        if ($checkpoint.Count -ne 1 -or $checkpoint[0].State -ne 'Off') {
            throw 'The transaction-owned offline clean checkpoint could not be found for restoration.'
        }
        Stop-GuestVmSafely -VmId ([Guid]$Transaction.VmId)
        Restore-VMSnapshot -VMSnapshot $checkpoint[0] -Confirm:$false -ErrorAction Stop
        $vm = Get-PinnedVm -VmId ([Guid]$Transaction.VmId)
        if ($vm.State -ne 'Off') { throw 'The clean baseline checkpoint restore did not leave the VM Off.' }
        Start-VM -VM $vm -ErrorAction Stop | Out-Null
        $null = Wait-ForVmState -VmId ([Guid]$Transaction.VmId) -State Running -TimeoutSeconds 300
        $Transaction.Stage = 'CheckpointRestored'
        Write-Transaction -Transaction $Transaction
    }

    if ($Transaction.Stage -eq 'CheckpointRestored') {
        $finalPair = Get-FinalCredentialPair -Transaction $Transaction
        try {
            $verification = Test-GuestAndVmBaseline -VmId ([Guid]$Transaction.VmId) `
                -SessionCredential $finalPair.Session -RunnerCredential $finalPair.Runner `
                -ExpectedDiskPath $Transaction.NewDiskPath
            $verification.CheckpointRestored = $true
            $Transaction.BaselineVerification = $verification
        }
        finally {
            $finalPair.Session.Password.Dispose()
            $finalPair.Runner.Password.Dispose()
        }
        $manifestPath = Join-Path $transactionRoot 'clean-baseline-manifest.json'
        $manifest = New-CleanBaselineManifest -Transaction $Transaction
        [IO.File]::WriteAllText($manifestPath,
            ($manifest | ConvertTo-Json -Depth 8),
            [Text.UTF8Encoding]::new($false))
        Protect-TransactionFile -Path $manifestPath
        $Transaction.Stage = 'Completed'
        Write-Transaction -Transaction $Transaction
        Remove-TransactionBootstrapSecrets -Transaction $Transaction
        Restore-TaskRunningState -Transaction $Transaction
    }

    if ($Transaction.Stage -eq 'Completed') {
        Restore-TaskRunningState -Transaction $Transaction
        Remove-TransactionBootstrapSecrets -Transaction $Transaction
        return [pscustomobject]@{
            Result = 'CLEAN_BASELINE_VERIFIED'
            VmId = $Transaction.VmId
            VmName = $Transaction.VmName
            Stage = $Transaction.Stage
            BaselineObservation = 'PASS'
            IsolationVerified = $true
            SecureBoot = 'On'
            TpmEnabled = $true
            CleanInstallationVerified = [bool]$Transaction.BaselineVerification.CleanInstallationVerified
            CheckpointRestored = [bool]$Transaction.BaselineVerification.CheckpointRestored
            CheckpointId = $Transaction.CleanCheckpointId
            BridgeTaskRestored = [bool]$Transaction.SupervisorTaskWasRunning
            OldDiskChainPreserved = $true
            OldCheckpointsPreserved = $true
            ManifestPath = (Join-Path $transactionRoot 'clean-baseline-manifest.json')
        }
    }
}

if ($PSVersionTable.PSVersion.Major -ne 5 -or -not [Environment]::Is64BitProcess) {
    throw 'Run this script with 64-bit Windows PowerShell 5.1.'
}
Assert-RegularPath -Path $root -MustExist -Directory
Assert-RegularPath -Path $modulePath -MustExist
Assert-RegularPath -Path $isolationPath -MustExist
$configuration = Get-PinnedConfiguration
$vmId = [Guid]$configuration.VmId

if ($Mode -eq 'PreflightOnly') {
    $vm = Get-PinnedVm -VmId $vmId
    if ($vm.State -ne 'Running') { throw 'The existing VM is not Running; preflight will not start or modify it.' }
    $null = & $isolationPath -VmId $vmId
    $firmware = Get-VMFirmware -VM $vm -ErrorAction Stop
    $security = Get-VMSecurity -VM $vm -ErrorAction Stop
    $keyProtector = Get-VMKeyProtector -VM $vm -ErrorAction Stop
    $task = Get-ScheduledTask -TaskName $expectedTaskName -ErrorAction Stop
    $isoExists = Test-Path -LiteralPath $isoPath -PathType Leaf
    $isoHash = if ($isoExists) { Get-FileSha256 -Path $isoPath } else { $null }
    if (-not $isoExists -or $isoHash -cne $expectedIsoSha256) {
        throw 'The approved Windows ISO is missing or its SHA-256 differs.'
    }
    if ($firmware.SecureBoot.ToString() -ne 'On' -or
        $firmware.SecureBootTemplate.ToString() -ne 'MicrosoftWindows' -or
        -not $security.TpmEnabled -or -not $keyProtector -or
        -not $task.Settings.Enabled -or $task.Principal.RunLevel -ne 'Limited') {
        throw 'A required Secure Boot, TPM, key protector, or supervisor task safety check failed.'
    }
    [pscustomobject]@{
        Result = 'PREFLIGHT_PASS'
        Mode = $Mode
        VmId = [string]$vmId
        VmName = $expectedVmName
        VmState = [string]$vm.State
        VmCreated = $false
        SecureBoot = $firmware.SecureBoot.ToString()
        SecureBootTemplate = $firmware.SecureBootTemplate.ToString()
        TpmEnabled = [bool]$security.TpmEnabled
        KeyProtectorConfigured = [bool]$keyProtector
        NetworkDisconnected = $true
        ExistingCheckpointCount = @(Get-VMSnapshot -VM $vm -ErrorAction Stop).Count
        WindowsIsoSha256 = $isoHash
        WindowsImageIndex = 5
        AdminRequiredForFullImageInspection = $true
        TransactionExists = (Test-Path -LiteralPath $transactionRoot)
        ChangedVm = $false
        StartedBridge = $false
    } | ConvertTo-Json -Depth 4
    return
}

Assert-Elevated
if (-not [string]::Equals([IO.Path]::GetFullPath($root),
        [IO.Path]::GetFullPath([string]$configuration.RepositoryRoot),
        [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The current repository path does not match the protected supervisor configuration.'
}

if ($Mode -eq 'Install') {
    if (Test-Path -LiteralPath $transactionRoot -PathType Container) {
        Set-TransactionDirectoryAcl -Path $transactionRoot
        $transaction = Read-Transaction
        if ($transaction.VmId -cne [string]$vmId -or
            -not [string]::Equals([IO.Path]::GetFullPath([string]$transaction.RepositoryRoot), $root,
                [StringComparison]::OrdinalIgnoreCase)) {
            throw 'The saved transaction does not match the current pinned VM and repository.'
        }
    }
    else {
        $transaction = Initialize-Transaction -Configuration $configuration
    }
}
else {
    if (-not (Test-Path -LiteralPath $transactionRoot -PathType Container)) {
        throw "No baseline transaction exists at '$transactionRoot'; nothing can be resumed or rolled back."
    }
    Set-TransactionDirectoryAcl -Path $transactionRoot
    $transaction = Read-Transaction
    if ($transaction.VmId -cne [string]$vmId -or
        -not [string]::Equals([IO.Path]::GetFullPath([string]$transaction.RepositoryRoot), $root,
            [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The saved transaction does not match the current pinned VM and repository.'
    }
}

if ($Mode -eq 'Rollback') {
    if ($transaction.Stage -eq 'RolledBack') {
        [pscustomobject]@{
            Result = 'ALREADY_ROLLED_BACK'
            VmId = $transaction.VmId
            VmName = $transaction.VmName
            VmCreated = $false
            OldDiskChainPreserved = $true
            OldCheckpointsPreserved = $true
            NewDiskRetainedForInspection = (Test-Path -LiteralPath $transaction.NewDiskPath -PathType Leaf)
        } | ConvertTo-Json -Depth 4
        return
    }
    Restore-OriginalVmConfiguration -Transaction $transaction
    [pscustomobject]@{
        Result = 'ROLLED_BACK'
        VmId = $transaction.VmId
        VmName = $transaction.VmName
        VmCreated = $false
        OldDiskChainPreserved = $true
        OldCheckpointsPreserved = $true
        NewDiskRetainedForInspection = (Test-Path -LiteralPath $transaction.NewDiskPath -PathType Leaf)
        TransactionRoot = $transactionRoot
    } | ConvertTo-Json -Depth 4
    return
}

if ($Mode -eq 'Resume' -and $transaction.Stage -eq 'RolledBack') {
    throw 'This transaction was rolled back and cannot be resumed.'
}

if ($transaction.Stage -ne 'Completed') {
    if (-not (Test-Path -LiteralPath $transaction.WindowsIsoPath -PathType Leaf) -or
        (Get-FileSha256 -Path $transaction.WindowsIsoPath) -cne $expectedIsoSha256) {
        throw 'The approved Windows ISO is missing or changed; transaction state was preserved.'
    }
}

$result = Complete-Transaction -Transaction $transaction
$result | ConvertTo-Json -Depth 10
