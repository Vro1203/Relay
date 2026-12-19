#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter()]
    [System.Management.Automation.Runspaces.PSSession]$Session,

    [Parameter()]
    [System.Management.Automation.Runspaces.PSSession]$RunnerSession,

    [Parameter()]
    [System.Management.Automation.PSCredential]$Credential,

    [Parameter()]
    [ValidateSet('Publish', 'Installer')]
    [string]$ArtifactKind = 'Publish',

    [Parameter()]
    [string]$ArtifactPath,

    [Parameter()]
    [string]$EicarRunnerPublishPath,

    [Parameter()]
    [ValidateSet('COTL', 'SHIELD', 'WALKI', 'UPDATES')]
    [string]$TestAssetSet,

    [Parameter()]
    [string]$RepositoryRoot,

    [Parameter()]
    [string]$VmName = 'RELAY TEST LAB',

    [Parameter()]
    [string]$ExpectedGuestName = 'RELAY-TEST-LAB',

    [Parameter()]
    [string]$GuestRoot = 'C:\RelayTestLab',

    [Parameter()]
    [switch]$ConfirmCleanCheckpointApplied,

    [Parameter()]
    [switch]$UseCurrentTestBaseline,

    [Parameter()]
    [switch]$InspectBaseline,

    [Parameter()]
    [switch]$ConfirmNoHostDriveRedirection,

    [Parameter()]
    [switch]$ConfirmOnlyDisposableGuestDisks,

    [Parameter()]
    [switch]$SkipHostBuild,

    [Parameter()]
    [switch]$DeferHostSQLiteVerification,

    [Parameter()]
    [switch]$RunEicarTests,

    [Parameter()]
    [switch]$StageTestAssets,

    [Parameter()]
    [switch]$StartOfflineSuite,

    [Parameter()]
    [string]$ScenarioRunnerPublishPath,

    [Parameter()]
    [string]$ShieldAssetRunId,

    [Parameter()]
    [string]$WalkiAssetRunId,

    [Parameter()]
    [string]$UpdatesAssetRunId,

    [Parameter()]
    [string]$RunId
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$runEicarTestsParameterBound = $PSBoundParameters.ContainsKey('RunEicarTests')

function Invoke-CheckedProcess {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [Parameter(Mandatory = $true)][string]$Step
    )

    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Step failed with exit code $LASTEXITCODE."
    }
}

function Assert-HyperVIsolation {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][bool]$NoHostRedirectionConfirmed,
        [Parameter(Mandatory = $true)][bool]$DisposableDisksConfirmed
    )

    try {
        $vms = @(Get-VM -Name $Name -ErrorAction Stop)
    }
    catch {
        throw "Cannot inspect Hyper-V VM '$Name'. Run this script from a PowerShell session authorized to read Hyper-V configuration; do not elevate the whole IDE. Details: $($_.Exception.Message)"
    }
    if ($vms.Count -ne 1) {
        throw "Expected exactly one Hyper-V VM named '$Name'."
    }
    $vm = $vms[0]
    if ($vm.State -ne 'Running') {
        throw "VM '$Name' must already be running. This script never starts or restores a VM."
    }
    if ($vm.Generation -ne 2) {
        throw "VM '$Name' is Generation $($vm.Generation); expected Generation 2 for the stated Windows 11 guest."
    }

    $adapters = @(Get-VMNetworkAdapter -VM $vm -ErrorAction Stop)
    if (@($adapters | Where-Object { -not [string]::IsNullOrWhiteSpace($_.SwitchName) }).Count -gt 0) {
        throw "VM '$Name' has a connected network adapter. This test lab requires disconnected adapters; the script does not change networking."
    }
    $drives = @(Get-VMHardDiskDrive -VM $vm -ErrorAction Stop)
    if ($drives.Count -eq 0) {
        throw "VM '$Name' has no virtual hard disk; refusing to run tests without a disposable guest disk."
    }
    $virtualDiskPaths = New-Object System.Collections.Generic.List[string]
    foreach ($drive in $drives) {
        if ([string]::IsNullOrWhiteSpace($drive.Path) -or
            $drive.Path -match '^(?i)\\\\\.\\PhysicalDrive' -or
            [IO.Path]::GetExtension($drive.Path) -ieq '.vhds') {
            throw "VM disk '$($drive.Path)' is a physical or shared VHD Set disk. Only ordinary guest-owned VHD/VHDX files are accepted."
        }
        $diskPath = [IO.Path]::GetFullPath($drive.Path)
        for ($depth = 0; $depth -lt 32; $depth++) {
            $extension = [IO.Path]::GetExtension($diskPath)
            if ($extension -notin @('.vhd', '.vhdx', '.avhdx')) {
                throw "VM disk chain contains unsupported media '$diskPath'."
            }
            if ($virtualDiskPaths -contains $diskPath) {
                throw "VM disks have a shared or cyclic virtual disk chain at '$diskPath'."
            }
            $virtualDiskPaths.Add($diskPath)
            if (Get-Command Get-DiskImage -ErrorAction SilentlyContinue) {
                try {
                    $hostImage = Get-DiskImage -ImagePath $diskPath -ErrorAction Stop
                }
                catch {
                    throw "Unable to verify whether guest disk '$diskPath' is attached to the host: $($_.Exception.Message)"
                }
                if ($hostImage -and $hostImage.Attached) {
                    throw "VM disk '$diskPath' is also attached to the host."
                }
            }
            $vhd = Get-VHD -Path $diskPath -ErrorAction Stop
            if ([string]::IsNullOrWhiteSpace($vhd.ParentPath)) {
                break
            }
            $diskPath = [IO.Path]::GetFullPath($vhd.ParentPath)
        }
        if ($depth -eq 32) {
            throw "VM disk chain for '$($drive.Path)' exceeds the inspection limit."
        }
    }
    $allVMs = @(Get-VM -ErrorAction Stop)
    foreach ($otherVm in ($allVMs | Where-Object { $_.Id -ne $vm.Id })) {
        foreach ($otherDrive in @(Get-VMHardDiskDrive -VM $otherVm -ErrorAction Stop)) {
            if ([string]::IsNullOrWhiteSpace($otherDrive.Path) -or
                [IO.Path]::GetExtension($otherDrive.Path) -notin @('.vhd', '.vhdx', '.avhdx')) {
                throw "Cannot verify the disk isolation of another VM '$($otherVm.Name)'."
            }
            $otherPath = [IO.Path]::GetFullPath($otherDrive.Path)
            for ($depth = 0; $depth -lt 32; $depth++) {
                if ($virtualDiskPaths -contains $otherPath) {
                    throw "Guest disk '$otherPath' is also present in the virtual disk chain of VM '$($otherVm.Name)'."
                }
                $otherVhd = Get-VHD -Path $otherPath -ErrorAction Stop
                if ([string]::IsNullOrWhiteSpace($otherVhd.ParentPath)) {
                    break
                }
                $otherPath = [IO.Path]::GetFullPath($otherVhd.ParentPath)
            }
            if ($depth -eq 32) {
                throw "Another VM's disk chain for '$($otherDrive.Path)' exceeds the inspection limit; isolation cannot be confirmed."
            }
        }
    }

    $dvdDrives = @(Get-VMDvdDrive -VM $vm -ErrorAction Stop |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_.Path) })
    if ($dvdDrives.Count -gt 0) {
        throw "VM '$Name' has host-backed DVD/ISO media attached. Detach it before testing to avoid exposing host files."
    }

    $snapshots = @(Get-VMSnapshot -VM $vm -ErrorAction Stop)
    $labReadyCheckpoint = @($snapshots | Where-Object { $_.Name -eq 'RELAY LAB READY' })
    if ($labReadyCheckpoint.Count -ne 1) {
        throw "Expected exactly one 'RELAY LAB READY' checkpoint for '$Name'. No checkpoint will be restored."
    }
    $cleanCheckpoint = @($snapshots | Where-Object { $_.Name -eq 'CLEAN WINDOWS' })
    if ($cleanCheckpoint.Count -eq 0) {
        Write-Warning "No checkpoint named 'CLEAN WINDOWS' was found. No checkpoint will be restored."
    }

    [pscustomobject]@{
        Name             = $vm.Name
        State            = [string]$vm.State
        Generation       = $vm.Generation
        NetworkSwitches  = @($adapters | ForEach-Object { $_.SwitchName } | Where-Object { $_ })
        VirtualDisks     = @($virtualDiskPaths | ForEach-Object { [IO.Path]::GetFileName($_) })
        CleanCheckpoint  = ($cleanCheckpoint.Count -gt 0)
        LabReadyCheckpointExists = $true
        HostDriveRedirectionConfirmed = $NoHostRedirectionConfirmed
        DisposableGuestDisksConfirmed = $DisposableDisksConfirmed
        IsolationVerified = $true
    }
}

function New-TestAssetStageManifest {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][ValidateSet('COTL', 'SHIELD', 'WALKI', 'UPDATES')][string]$AssetSet
    )

    $inputRoot = [IO.Path]::GetFullPath((Join-Path $Root 'artifacts\testlab-inputs')).TrimEnd('\') + '\'
    $sourceRoot = [IO.Path]::GetFullPath((Join-Path $inputRoot $AssetSet))
    if (-not $sourceRoot.StartsWith($inputRoot, [StringComparison]::OrdinalIgnoreCase) -or
        -not (Test-Path -LiteralPath $sourceRoot -PathType Container)) {
        throw "Expected test assets under artifacts\testlab-inputs\$AssetSet."
    }
    $ancestorEntries = @(
        Get-Item -LiteralPath $Root -Force
        Get-Item -LiteralPath (Join-Path $Root 'artifacts') -Force
        Get-Item -LiteralPath $inputRoot.TrimEnd('\') -Force
        Get-Item -LiteralPath $sourceRoot -Force
    )
    if (@($ancestorEntries | Where-Object {
        $_.Attributes -band [IO.FileAttributes]::ReparsePoint
    }).Count -gt 0) {
        throw 'Reparse points are not accepted in the repository test asset path.'
    }

    $requiredDirectories = switch ($AssetSet) {
        'COTL' { @('Game', 'Mods') }
        'SHIELD' { @('Archives') }
        'WALKI' { @('Fixtures') }
        'UPDATES' { @('Current', 'Proposed', 'Fixtures') }
    }
    $topLevel = @(Get-ChildItem -LiteralPath $sourceRoot -Force)
    if (@($topLevel | Where-Object {
        $_.Attributes -band [IO.FileAttributes]::ReparsePoint
    }).Count -gt 0) {
        throw 'Reparse points are not accepted in test asset sets.'
    }
    $expectedTopLevel = @($requiredDirectories) + @('sources.json')
    $unexpectedEntries = @($topLevel | Where-Object { $_.Name -notin $expectedTopLevel })
    if ($unexpectedEntries.Count -gt 0) {
        throw "Unexpected top-level test asset entries: $($unexpectedEntries.Name -join ', ')."
    }
    foreach ($directory in $requiredDirectories) {
        if (-not (Test-Path -LiteralPath (Join-Path $sourceRoot $directory) -PathType Container)) {
            throw "Test asset set '$AssetSet' is missing required folder '$directory'."
        }
    }

    $descendantEntries = @(Get-ChildItem -LiteralPath $sourceRoot -Recurse -Force)
    $reparseEntries = @($descendantEntries | Where-Object {
        $_.Attributes -band [IO.FileAttributes]::ReparsePoint
    })
    if ($reparseEntries.Count -gt 0) {
        throw "Reparse points are not accepted in test asset sets: $($reparseEntries[0].FullName)."
    }

    $files = @(Get-ChildItem -LiteralPath $sourceRoot -Recurse -File -Force)
    if ($files.Count -eq 0 -or $files.Count -gt 50000) {
        throw "Test asset set file count $($files.Count) is outside the supported range 1..50000."
    }
    $totalBytes = [long](($files | Measure-Object -Property Length -Sum).Sum)
    if ($totalBytes -gt (30 * 1GB)) {
        throw "Test asset set is $totalBytes bytes; the transfer limit is 30 GiB."
    }

    if ($AssetSet -eq 'COTL') {
        if (@($files | Where-Object {
            $_.FullName.StartsWith((Join-Path $sourceRoot 'Game\'), [StringComparison]::OrdinalIgnoreCase) -and
                $_.Extension -ieq '.exe'
        }).Count -eq 0) {
            throw 'The COTL Game folder must contain the game executable; the bridge will never run it.'
        }
        if (@($files | Where-Object {
            $_.FullName.StartsWith((Join-Path $sourceRoot 'Mods\'), [StringComparison]::OrdinalIgnoreCase) -and
                $_.Extension -in @('.zip', '.7z', '.rar')
        }).Count -eq 0) {
            throw 'The COTL Mods folder must contain at least one .zip, .7z or .rar archive.'
        }
    }
    elseif (@($files | Where-Object {
        $_.Extension -in @('.zip', '.7z', '.rar')
    }).Count -eq 0) {
        throw "Test asset set '$AssetSet' must contain at least one .zip, .7z or .rar archive."
    }

    $metadataPath = Join-Path $sourceRoot 'sources.json'
    if (-not (Test-Path -LiteralPath $metadataPath -PathType Leaf)) {
        throw "Test asset set '$AssetSet' requires sources.json with source/version provenance."
    }
    $metadataText = Get-Content -LiteralPath $metadataPath -Raw -ErrorAction Stop
    if ($metadataText -match '(?i)"[^"]*(?:password|token|secret|api.?key|authorization)[^"]*"\s*:') {
        throw 'sources.json appears to contain a credential field; remove credentials before staging.'
    }
    try {
        $metadata = ConvertFrom-Json -InputObject $metadataText -ErrorAction Stop
    }
    catch {
        throw "sources.json is not valid JSON: $($_.Exception.Message)"
    }
    if ([int]$metadata.formatVersion -ne 1 -or
        [string]$metadata.testSet -ne $AssetSet -or
        @($metadata.items).Count -eq 0) {
        throw "sources.json must declare formatVersion=1, testSet='$AssetSet', and at least one item."
    }
    foreach ($item in @($metadata.items)) {
        $sourceUri = $null
        if ([string]::IsNullOrWhiteSpace([string]$item.name) -or
            [string]::IsNullOrWhiteSpace([string]$item.version) -or
            -not [Uri]::TryCreate([string]$item.sourceUrl, [UriKind]::Absolute, [ref]$sourceUri) -or
            $sourceUri.Scheme -ne 'https' -or
            -not [string]::IsNullOrWhiteSpace($sourceUri.UserInfo) -or
            [string]$item.sourceUrl -match '(?i)[?&](?:access_token|token|api.?key|password|pass|secret|client_secret)=') {
            throw 'Each sources.json item must include a name, version, public HTTPS sourceUrl and no credential-like URL parameters.'
        }
    }

    $seenPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $manifestFiles = @(foreach ($file in $files) {
        $relativePath = $file.FullName.Substring($sourceRoot.Length).TrimStart('\')
        if ([IO.Path]::IsPathRooted($relativePath) -or
            $relativePath -match '(^|[\\/])\.\.([\\/]|$)' -or
            $relativePath.Contains(':') -or
            -not $seenPaths.Add($relativePath)) {
            throw "Unsafe or duplicate test asset path: '$relativePath'."
        }
        if ([long]$file.Length -gt (16 * 1GB)) {
            throw "Test asset '$relativePath' exceeds the 16 GiB per-file limit."
        }
        [pscustomobject]@{
            Path = $relativePath
            Length = [long]$file.Length
            SHA256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256 -ErrorAction Stop).Hash
        }
    })
    $manifest = [pscustomobject]@{
        FormatVersion = 1
        TestAssetSet = $AssetSet
        CreatedUtc = [DateTime]::UtcNow.ToString('o')
        FileCount = $manifestFiles.Count
        TotalBytes = $totalBytes
        Files = @($manifestFiles)
    }
    $manifestJson = $manifest | ConvertTo-Json -Depth 6
    [pscustomobject]@{
        SourceRoot = $sourceRoot
        Manifest = $manifest
        ManifestJson = $manifestJson
        ManifestSHA256 = $null
    }
}

function Invoke-TestAssetStage {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$RunId,
        [Parameter(Mandatory = $true)][ValidateSet('COTL', 'SHIELD', 'WALKI', 'UPDATES')][string]$AssetSet,
        [Parameter(Mandatory = $true)][string]$GuestRoot,
        [Parameter(Mandatory = $true)][System.Management.Automation.Runspaces.PSSession]$Session,
        [Parameter(Mandatory = $true)]$HyperVReport,
        [Parameter(Mandatory = $true)]$GuestIdentity,
        [Parameter(Mandatory = $true)][string]$HostReportRoot,
        [Parameter(Mandatory = $true)][string]$RelativeReportRoot
    )

    $assetManifest = New-TestAssetStageManifest -Root $Root -AssetSet $AssetSet
    $manifestPath = Join-Path $HostReportRoot 'asset-manifest.json'
    $assetManifest.ManifestJson | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    $assetManifest.ManifestSHA256 = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash

    $requiredBytes = [long]$assetManifest.Manifest.TotalBytes
    $guestDestination = Invoke-Command -Session $Session -ArgumentList $AssetSet, $RunId, $requiredBytes -ErrorAction Stop -ScriptBlock {
        param($setName, $id, $requiredBytes)
        $ErrorActionPreference = 'Stop'
        Set-StrictMode -Version Latest
        if ($setName -notin @('COTL', 'SHIELD', 'WALKI', 'UPDATES') -or
            $id -notmatch '^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$') {
            throw 'Invalid fixed test asset set or run ID.'
        }
        $relayRoot = 'C:\RelayTestLab'
        $testInputsRoot = Join-Path $relayRoot 'TestInputs'
        $setRoot = Join-Path $testInputsRoot $setName
        $destination = Join-Path $setRoot $id
        foreach ($path in @($relayRoot, $testInputsRoot, $setRoot)) {
            if (Test-Path -LiteralPath $path) {
                $entry = Get-Item -LiteralPath $path -Force
                if (-not $entry.PSIsContainer -or
                    ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    throw "Guest test input path is not a plain directory: '$path'."
                }
            }
            else {
                $null = New-Item -ItemType Directory -Path $path -ErrorAction Stop
            }
        }
        if (Test-Path -LiteralPath $destination) {
            throw "Guest test asset destination already exists; refusing to overwrite '$destination'."
        }
        $systemDrive = Get-CimInstance -ClassName Win32_LogicalDisk -Filter "DeviceID='C:'" -ErrorAction Stop
        if (-not $systemDrive -or [long]$systemDrive.FreeSpace -lt ([long]$requiredBytes + 1GB)) {
            throw 'Guest C: does not have the required free space plus a 1 GiB safety margin.'
        }
        $null = New-Item -ItemType Directory -Path $destination -ErrorAction Stop
        $destination
    }

    $manifestGuestPath = Join-Path $guestDestination '_relay-testlab-manifest.json'
    Copy-Item -ToSession $Session -LiteralPath $manifestPath -Destination $manifestGuestPath -ErrorAction Stop

    Invoke-Command -Session $Session -ArgumentList $guestDestination, $AssetSet, $RunId -ErrorAction Stop -ScriptBlock {
        param($destination, $setName, $id)
        $ErrorActionPreference = 'Stop'
        Set-StrictMode -Version Latest
        $expectedDestination = [IO.Path]::GetFullPath((Join-Path (Join-Path (Join-Path 'C:\RelayTestLab' 'TestInputs') $setName) $id))
        if (-not [string]::Equals([IO.Path]::GetFullPath($destination), $expectedDestination, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Guest destination did not match the fixed test-input path.'
        }
        $manifestPath = Join-Path $destination '_relay-testlab-manifest.json'
        $manifest = Get-Content -LiteralPath $manifestPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
        if ($manifest.FormatVersion -ne 1 -or $manifest.TestAssetSet -ne $setName -or
            $manifest.FileCount -ne @($manifest.Files).Count) {
            throw 'Transferred asset manifest has invalid metadata.'
        }
        $directories = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($file in @($manifest.Files)) {
            $relativePath = [string]$file.Path
            if ([IO.Path]::IsPathRooted($relativePath) -or
                $relativePath -match '(^|[\\/])\.\.([\\/]|$)' -or
                $relativePath.Contains(':')) {
                throw "Manifest contains an unsafe relative path: '$relativePath'."
            }
            $target = [IO.Path]::GetFullPath((Join-Path $destination $relativePath))
            $prefix = [IO.Path]::GetFullPath($destination).TrimEnd('\') + '\'
            if (-not $target.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                throw "Manifest path escapes the dedicated guest staging directory: '$relativePath'."
            }
            $parent = Split-Path -Parent $relativePath
            while (-not [string]::IsNullOrWhiteSpace($parent)) {
                $null = $directories.Add($parent)
                $parent = Split-Path -Parent $parent
            }
        }
        foreach ($relativeDirectory in ($directories | Sort-Object Length)) {
            $directoryPath = [IO.Path]::GetFullPath((Join-Path $destination $relativeDirectory))
            if (-not $directoryPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                throw "Manifest directory escapes the dedicated guest staging directory: '$relativeDirectory'."
            }
            $null = New-Item -ItemType Directory -Path $directoryPath -ErrorAction Stop
        }
    }

    foreach ($entry in @($assetManifest.Manifest.Files)) {
        $sourceFile = Join-Path $assetManifest.SourceRoot $entry.Path
        $currentFile = Get-Item -LiteralPath $sourceFile -Force -ErrorAction Stop
        if (($currentFile.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            [long]$currentFile.Length -ne [long]$entry.Length -or
            (Get-FileHash -LiteralPath $sourceFile -Algorithm SHA256 -ErrorAction Stop).Hash -ne $entry.SHA256) {
            throw "Source asset changed after manifest creation: '$($entry.Path)'."
        }
        $destinationFile = Join-Path $guestDestination $entry.Path
        Copy-Item -ToSession $Session -LiteralPath $sourceFile -Destination $destinationFile -ErrorAction Stop
    }

    $guestVerification = Invoke-Command -Session $Session -ArgumentList $guestDestination, $AssetSet, $RunId -ErrorAction Stop -ScriptBlock {
        param($destination, $setName, $id)
        $ErrorActionPreference = 'Stop'
        Set-StrictMode -Version Latest
        $expectedDestination = [IO.Path]::GetFullPath((Join-Path (Join-Path (Join-Path 'C:\RelayTestLab' 'TestInputs') $setName) $id))
        if (-not [string]::Equals([IO.Path]::GetFullPath($destination), $expectedDestination, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Guest destination did not match the fixed test-input path.'
        }
        $manifestPath = Join-Path $destination '_relay-testlab-manifest.json'
        $manifestText = Get-Content -LiteralPath $manifestPath -Raw -ErrorAction Stop
        $manifest = ConvertFrom-Json -InputObject $manifestText -ErrorAction Stop
        $root = [IO.Path]::GetFullPath($destination).TrimEnd('\') + '\'
        $expectedFiles = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $verifiedBytes = [long]0
        foreach ($file in @($manifest.Files)) {
            $relativePath = [string]$file.Path
            if ([IO.Path]::IsPathRooted($relativePath) -or
                $relativePath -match '(^|[\\/])\.\.([\\/]|$)' -or
                $relativePath.Contains(':')) {
                throw "Manifest contains an unsafe relative path: '$relativePath'."
            }
            $target = [IO.Path]::GetFullPath((Join-Path $destination $relativePath))
            if (-not $target.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -or
                -not (Test-Path -LiteralPath $target -PathType Leaf)) {
                throw "Expected staged file is missing or escapes the destination: '$relativePath'."
            }
            $item = Get-Item -LiteralPath $target -Force
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                [long]$item.Length -ne [long]$file.Length -or
                (Get-FileHash -LiteralPath $target -Algorithm SHA256 -ErrorAction Stop).Hash -ne [string]$file.SHA256) {
                throw "Staged file failed size/SHA-256 verification: '$relativePath'."
            }
            $null = $expectedFiles.Add($relativePath)
            $verifiedBytes += [long]$item.Length
        }
        $actualFiles = @(Get-ChildItem -LiteralPath $destination -Recurse -File -Force)
        $extraFiles = @($actualFiles | Where-Object {
            $_.FullName -ne $manifestPath -and
                -not $expectedFiles.Contains($_.FullName.Substring($root.Length))
        })
        if ($extraFiles.Count -gt 0 -or ($actualFiles.Count - 1) -ne $expectedFiles.Count) {
            throw 'Guest staging directory contains unexpected or missing files.'
        }
        $reparsePoints = @(Get-ChildItem -LiteralPath $destination -Recurse -Force |
            Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint })
        if ($reparsePoints.Count -gt 0) {
            throw 'Guest staging directory contains a reparse point.'
        }
        [pscustomobject]@{
            Destination = $destination
            FileCount = $expectedFiles.Count
            TotalBytes = $verifiedBytes
            ManifestSHA256 = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash
        }
    }

    if ($guestVerification.FileCount -ne $assetManifest.Manifest.FileCount -or
        [long]$guestVerification.TotalBytes -ne [long]$assetManifest.Manifest.TotalBytes -or
        $guestVerification.ManifestSHA256 -ne $assetManifest.ManifestSHA256) {
        throw 'Guest asset-stage verification did not match the host manifest.'
    }

    $report = [pscustomobject]@{
        RunId = $RunId
        Result = 'PASS'
        Operation = 'StageTestAssets'
        TestAssetSet = $AssetSet
        IsolationVerified = [bool]$HyperVReport.IsolationVerified
        GuestIdentity = $GuestIdentity
        BaselineState = [string]$HyperVReport.BaselineState
        SourceRelativePath = "artifacts\testlab-inputs\$AssetSet"
        GuestDestination = $guestVerification.Destination
        FilesVerified = [int]$guestVerification.FileCount
        TotalBytes = [long]$guestVerification.TotalBytes
        ManifestSHA256 = [string]$guestVerification.ManifestSHA256
        AssetManifest = 'asset-manifest.json'
        ExecutedGameOrModCode = $false
        CompletedUtc = [DateTime]::UtcNow.ToString('o')
        ReportDirectory = $RelativeReportRoot
    }
    $report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $HostReportRoot 'host-report.json') -Encoding UTF8
    return $report
}

function Assert-ScenarioRunnerPublish {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$PublishPath
    )

    $expectedPath = [IO.Path]::GetFullPath((Join-Path $Root 'artifacts\testlab\scenario-runner-publish'))
    $resolvedPath = [IO.Path]::GetFullPath($PublishPath)
    if (-not [string]::Equals($resolvedPath, $expectedPath, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Scenario runner must use the single approved artifacts\testlab\scenario-runner-publish directory.'
    }
    if (-not (Test-Path -LiteralPath $resolvedPath -PathType Container)) {
        throw "Scenario runner publish directory does not exist: '$resolvedPath'."
    }

    $files = @(Get-ChildItem -LiteralPath $resolvedPath -Recurse -File -Force)
    if ($files.Count -eq 0 -or $files.Count -gt 5000) {
        throw "Scenario runner publish file count $($files.Count) is outside the supported range 1..5000."
    }
    $reparsePoints = @(Get-ChildItem -LiteralPath $resolvedPath -Recurse -Force |
        Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint })
    if ($reparsePoints.Count -gt 0) {
        throw "Scenario runner publish contains a reparse point: '$($reparsePoints[0].FullName)'."
    }

    foreach ($requiredFile in @(
        'TestLabScenarioRunner.exe',
        'TestLabScenarioRunner.runtimeconfig.json',
        'TestLabScenarioRunner.deps.json',
        'coreclr.dll',
        'hostfxr.dll',
        'hostpolicy.dll',
        'clrjit.dll',
        'System.Private.CoreLib.dll',
        'Relay.Tests.dll',
        'Relay.App.dll',
        'Relay.Core.dll',
        'Relay.Infrastructure.dll',
        'Relay.GameProfiles.dll'
    )) {
        if (-not (Test-Path -LiteralPath (Join-Path $resolvedPath $requiredFile) -PathType Leaf)) {
            throw "Self-contained scenario runner publish is missing required file '$requiredFile'."
        }
    }

    $runtimeConfig = Get-Content -LiteralPath (Join-Path $resolvedPath 'TestLabScenarioRunner.runtimeconfig.json') -Raw |
        ConvertFrom-Json
    $includedFrameworks = @($runtimeConfig.runtimeOptions.includedFrameworks | Where-Object {
        $_.name -eq 'Microsoft.NETCore.App'
    })
    if ($includedFrameworks.Count -ne 1 -or
        $includedFrameworks[0].version -notlike '10.*' -or
        $runtimeConfig.runtimeOptions.PSObject.Properties['framework'] -or
        $runtimeConfig.runtimeOptions.PSObject.Properties['frameworks']) {
        throw 'Scenario runner runtimeconfig is not self-contained for .NET 10.'
    }
    $dependencies = Get-Content -LiteralPath (Join-Path $resolvedPath 'TestLabScenarioRunner.deps.json') -Raw |
        ConvertFrom-Json
    if ($dependencies.runtimeTarget.name -ne '.NETCoreApp,Version=v10.0/win-x64') {
        throw "Scenario runner targets an unexpected runtime: '$($dependencies.runtimeTarget.name)'."
    }

    $runner = Join-Path $resolvedPath 'TestLabScenarioRunner.exe'
    $stream = [IO.File]::OpenRead($runner)
    $reader = [IO.BinaryReader]::new($stream)
    try {
        $stream.Position = 0x3c
        $peOffset = $reader.ReadInt32()
        if ($peOffset -lt 0 -or $peOffset -gt ($stream.Length - 6)) {
            throw 'Scenario runner executable has an invalid PE header offset.'
        }
        $stream.Position = $peOffset
        if ([BitConverter]::ToString($reader.ReadBytes(4)) -ne '50-45-00-00' -or
            $reader.ReadUInt16() -ne 0x8664) {
            throw 'Scenario runner executable is not a valid Windows x64 PE.'
        }
    }
    finally {
        $reader.Dispose()
    }

    return [pscustomobject]@{
        PublishPath = $resolvedPath
        Files = $files
    }
}

function Invoke-TestLabOfflineSuite {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$RunId,
        [Parameter(Mandatory = $true)][string]$GuestRoot,
        [Parameter(Mandatory = $true)][System.Management.Automation.Runspaces.PSSession]$Session,
        [Parameter(Mandatory = $true)][System.Management.Automation.Runspaces.PSSession]$RunnerSession,
        [Parameter(Mandatory = $true)]$HyperVReport,
        [Parameter(Mandatory = $true)]$GuestIdentity,
        [Parameter(Mandatory = $true)]$GuestRunnerIdentity,
        [Parameter(Mandatory = $true)][string]$HostReportRoot,
        [Parameter(Mandatory = $true)][string]$RelativeReportRoot,
        [Parameter(Mandatory = $true)][string]$RunnerPublishPath,
        [Parameter(Mandatory = $true)][string]$ShieldRunId,
        [Parameter(Mandatory = $true)][string]$WalkiRunId,
        [Parameter(Mandatory = $true)][string]$UpdatesRunId
    )

    $stageIds = [ordered]@{
        SHIELD = $ShieldRunId
        WALKI = $WalkiRunId
        UPDATES = $UpdatesRunId
    }
    $runIdPattern = '^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$'
    foreach ($assetSet in $stageIds.Keys) {
        $stageRunId = [string]$stageIds[$assetSet]
        if ($stageRunId -notmatch $runIdPattern) {
            throw "Invalid staged asset RunId for '$assetSet'."
        }
        $stageReportPath = Join-Path $Root "artifacts\testlab\$stageRunId\collected\host-report.json"
        if (-not (Test-Path -LiteralPath $stageReportPath -PathType Leaf)) {
            throw "No staged asset report exists for '$assetSet' ($stageRunId)."
        }
        $stageReport = Get-Content -LiteralPath $stageReportPath -Raw | ConvertFrom-Json
        $destination = [string]$stageReport.GuestDestination
        $destinationValue = $stageReport.GuestDestination.PSObject.Properties['value']
        if ($destinationValue) {
            $destination = [string]$destinationValue.Value
        }
        $expectedDestination = Join-Path (Join-Path (Join-Path $GuestRoot 'TestInputs') $assetSet) $stageRunId
        if ($stageReport.Result -ne 'PASS' -or
            $stageReport.Operation -ne 'StageTestAssets' -or
            $stageReport.TestAssetSet -ne $assetSet -or
            -not [bool]$stageReport.IsolationVerified -or
            [bool]$stageReport.ExecutedGameOrModCode -or
            [string]::IsNullOrWhiteSpace([string]$stageReport.ManifestSHA256) -or
            -not [string]::Equals($destination, $expectedDestination, [StringComparison]::OrdinalIgnoreCase)) {
            throw "The recorded stage report for '$assetSet' is incomplete, failed or mismatched."
        }
    }

    $runner = Assert-ScenarioRunnerPublish -Root $Root -PublishPath $RunnerPublishPath
    $runnerRoot = $runner.PublishPath.TrimEnd('\') + '\'
    $runnerFiles = @($runner.Files | Sort-Object FullName)
    $totalBytes = [long](($runnerFiles | Measure-Object -Property Length -Sum).Sum)
    if ($totalBytes -gt (3 * 1GB)) {
        throw 'Scenario runner publish exceeds the 3 GiB transfer limit.'
    }
    $manifestEntries = @($runnerFiles | ForEach-Object {
        [pscustomobject]@{
            Path = $_.FullName.Substring($runnerRoot.Length)
            Length = [long]$_.Length
            SHA256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256 -ErrorAction Stop).Hash
        }
    })
    $manifestPath = Join-Path $HostReportRoot 'scenario-runner-manifest.json'
    $manifest = [pscustomobject]@{
        FormatVersion = 1
        FileCount = $manifestEntries.Count
        TotalBytes = $totalBytes
        Files = $manifestEntries
    }
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    $manifestHash = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256 -ErrorAction Stop).Hash
    $guestRunRoot = Join-Path $GuestRoot "Runs\$RunId"
    $guestRunnerRoot = Join-Path $guestRunRoot 'scenario-runner'
    $guestReportsRoot = Join-Path $guestRunRoot 'reports'
    $guestReportPath = Join-Path $guestReportsRoot 'offline-suite-report.json'
    $runnerExecutable = Join-Path $guestRunnerRoot 'TestLabScenarioRunner.exe'
    $runnerStarted = $false
    $startingReport = [pscustomobject]@{
        RunId = $RunId
        Result = 'STARTING'
        Operation = 'StartOfflineSuite'
        Suite = 'Offline16_4'
        IsolationVerified = [bool]$HyperVReport.IsolationVerified
        GuestIdentity = $GuestIdentity
        GuestRunnerIdentity = $GuestRunnerIdentity
        BaselineState = [string]$HyperVReport.BaselineState
        StageRunIds = $stageIds
        RunnerFilesVerified = $manifestEntries.Count
        RunnerBytesVerified = $totalBytes
        RunnerManifestSHA256 = $manifestHash
        GuestRunnerPID = $null
        GuestRunnerIsRunning = $false
        ExecutedGameOrModCode = $false
        ExecutedRelayTestCode = $false
        StartedUtc = [DateTime]::UtcNow.ToString('o')
        ReportDirectory = $RelativeReportRoot
    }
    $startingReport | ConvertTo-Json -Depth 12 |
        Set-Content -LiteralPath (Join-Path $HostReportRoot 'host-report.json') -Encoding UTF8

    try {
        $null = Invoke-Command -Session $RunnerSession -ArgumentList $guestRunRoot, $guestRunnerRoot, $guestReportsRoot -ErrorAction Stop -ScriptBlock {
            param($runRoot, $scenarioRoot, $reportsRoot)
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version Latest
            foreach ($path in @('C:\RelayTestLab', 'C:\RelayTestLab\Runs')) {
                if (-not (Test-Path -LiteralPath $path -PathType Container)) {
                    throw "Required fixed guest directory is missing: '$path'."
                }
                if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                    throw "Guest directory is a reparse point: '$path'."
                }
            }
            if (Test-Path -LiteralPath $runRoot) {
                throw "Guest suite run directory already exists: '$runRoot'."
            }
            $null = New-Item -ItemType Directory -Path $scenarioRoot -ErrorAction Stop
            $null = New-Item -ItemType Directory -Path $reportsRoot -ErrorAction Stop
        }

        Copy-Item -ToSession $RunnerSession -LiteralPath $manifestPath -Destination (Join-Path $guestRunnerRoot '_scenario-runner-manifest.json') -ErrorAction Stop
        foreach ($entry in $manifestEntries) {
            $source = Join-Path $runner.PublishPath $entry.Path
            if ((Get-FileHash -LiteralPath $source -Algorithm SHA256 -ErrorAction Stop).Hash -ne $entry.SHA256) {
                throw "Scenario runner publish changed during staging: '$($entry.Path)'."
            }
            $destination = Join-Path $guestRunnerRoot $entry.Path
            $destinationDirectory = Split-Path -Parent $destination
            $null = Invoke-Command -Session $RunnerSession -ArgumentList $destinationDirectory -ErrorAction Stop -ScriptBlock {
                param($path)
                $ErrorActionPreference = 'Stop'
                Set-StrictMode -Version Latest
                $null = New-Item -ItemType Directory -Path $path -Force -ErrorAction Stop
            }
            Copy-Item -ToSession $RunnerSession -LiteralPath $source -Destination $destination -ErrorAction Stop
        }

        $runnerSid = [string]$GuestRunnerIdentity.Sid
        $runnerExecution = Invoke-Command -Session $RunnerSession -ArgumentList `
            $guestRunnerRoot, $guestReportPath, $RunId, $ShieldRunId, $WalkiRunId, $UpdatesRunId, $manifestHash, $runnerSid -ErrorAction Stop -ScriptBlock {
            param($scenarioRoot, $reportPath, $runId, $shieldId, $walkiId, $updatesId, $expectedManifestHash, $expectedRunnerSid)
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version Latest
            $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
            $principal = [Security.Principal.WindowsPrincipal]::new($identity)
            if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or
                @($identity.Groups | Where-Object { $_.Value -eq 'S-1-5-32-544' }).Count -gt 0 -or
                $identity.User.Value -ne $expectedRunnerSid) {
                throw 'The dynamic guest runner must be started from its configured non-administrator PowerShell Direct session.'
            }
            $manifestPath = Join-Path $scenarioRoot '_scenario-runner-manifest.json'
            if ((Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256 -ErrorAction Stop).Hash -ne $expectedManifestHash) {
                throw 'Transferred scenario runner manifest SHA-256 mismatch.'
            }
            $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
            if ($manifest.FormatVersion -ne 1 -or $manifest.FileCount -ne @($manifest.Files).Count) {
                throw 'Transferred scenario runner manifest metadata is invalid.'
            }
            $expectedFiles = @{}
            foreach ($entry in @($manifest.Files)) {
                $relative = [string]$entry.Path
                if ([IO.Path]::IsPathRooted($relative) -or $relative -match '(^|[\\/])\.\.([\\/]|$)' -or $relative.Contains(':')) {
                    throw "Unsafe scenario runner payload path: '$relative'."
                }
                $target = [IO.Path]::GetFullPath((Join-Path $scenarioRoot $relative))
                $prefix = [IO.Path]::GetFullPath($scenarioRoot).TrimEnd('\') + '\'
                if (-not $target.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or
                    -not (Test-Path -LiteralPath $target -PathType Leaf)) {
                    throw "Scenario runner payload file is missing or escapes its root: '$relative'."
                }
                $item = Get-Item -LiteralPath $target -Force
                if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                    [long]$item.Length -ne [long]$entry.Length -or
                    (Get-FileHash -LiteralPath $target -Algorithm SHA256 -ErrorAction Stop).Hash -ne [string]$entry.SHA256) {
                    throw "Scenario runner payload verification failed: '$relative'."
                }
                $expectedFiles[$target] = $true
            }
            $actual = @(Get-ChildItem -LiteralPath $scenarioRoot -Recurse -File -Force |
                Where-Object { $_.Name -ne '_scenario-runner-manifest.json' })
            if ($actual.Count -ne $expectedFiles.Count) {
                throw 'Scenario runner directory contains unexpected or missing files.'
            }
            $exe = Join-Path $scenarioRoot 'TestLabScenarioRunner.exe'
            if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
                throw 'Verified scenario runner executable is missing in the guest.'
            }
            $stdoutPath = Join-Path (Split-Path -Parent $reportPath) 'offline-suite.stdout.log'
            $stderrPath = Join-Path (Split-Path -Parent $reportPath) 'offline-suite.stderr.log'
            $process = Start-Process -FilePath $exe -ArgumentList @(
                '--suite', 'Offline16_4',
                '--run-id', $runId,
                '--shield-run', $shieldId,
                '--walki-run', $walkiId,
                '--updates-run', $updatesId,
                '--report', $reportPath
            ) -WorkingDirectory $scenarioRoot -WindowStyle Hidden -PassThru `
                -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath -ErrorAction Stop
            Start-Sleep -Milliseconds 500
            $stillRunning = Get-Process -Id $process.Id -ErrorAction SilentlyContinue
            $reportJson = $null
            if (Test-Path -LiteralPath $reportPath -PathType Leaf) {
                $reportJson = Get-Content -LiteralPath $reportPath -Raw -ErrorAction Stop
            }
            [pscustomobject]@{
                ProcessId = [int]$process.Id
                IsRunning = ($null -ne $stillRunning)
                ReportJson = $reportJson
                StatusPath = Join-Path (Split-Path -Parent $reportPath) 'offline-suite-status.json'
                StdoutPath = $stdoutPath
                StderrPath = $stderrPath
            }
        }
        $runnerStarted = $true

        $scenarioReport = $null
        if (-not [string]::IsNullOrWhiteSpace([string]$runnerExecution.ReportJson)) {
            $scenarioReport = ConvertFrom-Json -InputObject ([string]$runnerExecution.ReportJson) -ErrorAction Stop
            Set-Content -LiteralPath (Join-Path $HostReportRoot 'offline-suite-report.json') `
                -Value ([string]$runnerExecution.ReportJson) -Encoding UTF8
            Copy-Item -FromSession $Session -Path $guestReportPath `
                -Destination (Join-Path $HostReportRoot 'guest-offline-suite-report.json') -ErrorAction Stop
        }
        $scenarioResult = if ($scenarioReport) { [string]$scenarioReport.Result } else { 'RUNNING' }
        if ($scenarioResult -notin @('PASS', 'FAIL', 'BLOCKED', 'CANCELLED', 'RUNNING')) {
            throw "Guest scenario runner returned an unsupported result '$scenarioResult'."
        }
        $hostReport = [pscustomobject]@{
            RunId = $RunId
            Result = $scenarioResult
            Operation = 'StartOfflineSuite'
            Suite = 'Offline16_4'
            IsolationVerified = [bool]$HyperVReport.IsolationVerified
            GuestIdentity = $GuestIdentity
            GuestRunnerIdentity = $GuestRunnerIdentity
            BaselineState = [string]$HyperVReport.BaselineState
            StageRunIds = $stageIds
            RunnerFilesVerified = $manifestEntries.Count
            RunnerBytesVerified = $totalBytes
            RunnerManifestSHA256 = $manifestHash
            GuestRunnerPID = [int]$runnerExecution.ProcessId
            GuestRunnerIsRunning = [bool]$runnerExecution.IsRunning
            ScenarioReport = if ($scenarioReport) { 'offline-suite-report.json' } else { $null }
            ExecutedGameOrModCode = $false
            ExecutedRelayTestCode = $true
            StartedUtc = [DateTime]::UtcNow.ToString('o')
            ReportDirectory = $RelativeReportRoot
        }
        $hostReport | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $HostReportRoot 'host-report.json') -Encoding UTF8
        return $hostReport
    }
    catch {
        $failureMessage = $_.Exception.Message
        $failureResult = if ($failureMessage -match 'non-administrator PowerShell Direct session') {
            'BLOCKED'
        }
        else {
            'FAIL'
        }
        $failedReport = [pscustomobject]@{
            RunId = $RunId
            Result = $failureResult
            Operation = 'StartOfflineSuite'
            Failure = $_.Exception.ToString()
            IsolationVerified = [bool]$HyperVReport.IsolationVerified
            GuestIdentity = $GuestIdentity
            BaselineState = [string]$HyperVReport.BaselineState
            StageRunIds = $stageIds
            RunnerManifestSHA256 = $manifestHash
            GuestRunnerPID = $null
            GuestRunnerIsRunning = $false
            ScenarioReport = $null
            ExecutedGameOrModCode = $false
            ExecutedRelayTestCode = $runnerStarted
            CompletedUtc = [DateTime]::UtcNow.ToString('o')
            ReportDirectory = $RelativeReportRoot
        }
        $failedReport | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $HostReportRoot 'host-report.json') -Encoding UTF8
        throw "Offline test suite failed. Evidence: '$RelativeReportRoot'. Details: $($_.Exception.Message)"
    }
}

function New-HostArtifact {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$RunId
    )

    $dotnet = (Get-Command dotnet -ErrorAction Stop).Source
    $solution = Join-Path $Root 'Relay.sln'
    $testFilter = 'FullyQualifiedName!~RelayShield_DetectsKnownEicarArchive&FullyQualifiedName!~RelayShield_FullScanDetectsKnownEicarArchive&FullyQualifiedName!~RelayShield_RealArchiveScanReturnsRecordedResult'
    Invoke-CheckedProcess -FilePath $dotnet -Arguments @(
        'build', $solution, '--configuration', 'Release', '--verbosity', 'minimal'
    ) -Step 'Host Release build'
    Invoke-CheckedProcess -FilePath $dotnet -Arguments @(
        'test', $solution, '--configuration', 'Release', '--no-build',
        '--verbosity', 'minimal', '--filter', $testFilter
    ) -Step 'Host safe Release tests'

    $runtimeProperties = @(
        '--configuration', 'Release',
        '--runtime', 'win-x64',
        '--self-contained', 'true',
        '-p:PublishTrimmed=false',
        '-p:PublishAot=false',
        '-p:UseAppHost=true',
        '-p:DebugType=None',
        '-p:DebugSymbols=false'
    )
    Invoke-CheckedProcess -FilePath $dotnet -Arguments (@(
        'build', (Join-Path $Root 'Relay.App\Relay.App.csproj'),
        '--no-incremental'
    ) + $runtimeProperties) -Step 'Host self-contained Release build'

    $publishPath = Join-Path $Root "artifacts\testlab\$RunId\app"
    New-Item -ItemType Directory -Path (Split-Path -Parent $publishPath) -Force | Out-Null
    Invoke-CheckedProcess -FilePath $dotnet -Arguments (@(
        'publish', (Join-Path $Root 'Relay.App\Relay.App.csproj'),
        '--no-build', '--output', $publishPath
    ) + $runtimeProperties) -Step 'Host win-x64 publish'

    $app = Join-Path $publishPath 'Relay.App.exe'
    if (-not (Test-Path -LiteralPath $app -PathType Leaf)) {
        throw 'Host publish did not produce Relay.App.exe.'
    }
    if (Get-ChildItem -LiteralPath $publishPath -Recurse -File -Filter '*.pdb') {
        throw 'Host publish contains unexpected PDB files.'
    }
    return $publishPath
}

function New-PayloadArchive {
    param(
        [Parameter(Mandatory = $true)][string]$SourcePath,
        [Parameter(Mandatory = $true)][string]$Kind,
        [Parameter(Mandatory = $true)][string]$RunDirectory,
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][bool]$IncludeEicarTestRunner,
        [Parameter()][string]$EicarTestRunnerPublishPath
    )

    $payloadRoot = Join-Path $RunDirectory 'payload-source'
    New-Item -ItemType Directory -Path $payloadRoot -Force | Out-Null
    if ($Kind -eq 'Publish') {
        Copy-Item -LiteralPath $SourcePath -Destination (Join-Path $payloadRoot 'app') -Recurse
        $appExe = Join-Path $payloadRoot 'app\Relay.App.exe'
        if (-not (Test-Path -LiteralPath $appExe -PathType Leaf)) {
            throw "The selected publish directory does not contain Relay.App.exe: '$SourcePath'."
        }
    }
    else {
        Copy-Item -LiteralPath $SourcePath -Destination (Join-Path $payloadRoot 'RELAY-Setup.exe')
    }
    if ($IncludeEicarTestRunner) {
        if ([string]::IsNullOrWhiteSpace($EicarTestRunnerPublishPath)) {
            $runnerOutput = New-EicarTestRunner -Root $Root -RunDirectory $RunDirectory
        }
        else {
            $runnerOutput = Assert-EicarTestRunnerPublish -PublishPath $EicarTestRunnerPublishPath
        }
        $testPayload = Join-Path $payloadRoot 'eicar-runner'
        New-Item -ItemType Directory -Path $testPayload -Force | Out-Null
        $publishFiles = @(Get-ChildItem -LiteralPath $runnerOutput -Recurse -File)
        if ($publishFiles.Count -eq 0) {
            throw 'The self-contained EICAR runner publish directory is empty.'
        }
        foreach ($publishFile in $publishFiles) {
            $relativePath = $publishFile.FullName.Substring($runnerOutput.Length).TrimStart('\')
            $destination = Join-Path $testPayload $relativePath
            $destinationDirectory = Split-Path -Parent $destination
            New-Item -ItemType Directory -Path $destinationDirectory -Force | Out-Null
            Copy-Item -LiteralPath $publishFile.FullName -Destination $destination -Force
            $copiedFile = Get-Item -LiteralPath $destination
            if ($copiedFile.Length -ne $publishFile.Length -or
                (Get-FileHash -LiteralPath $copiedFile.FullName -Algorithm SHA256).Hash -ne
                (Get-FileHash -LiteralPath $publishFile.FullName -Algorithm SHA256).Hash) {
                throw "EICAR runner publish file failed copy verification: '$relativePath'."
            }
        }
    }

    $files = @(Get-ChildItem -LiteralPath $payloadRoot -Recurse -File)
    $manifestEntries = foreach ($file in $files) {
        [pscustomobject]@{
            Path   = $file.FullName.Substring($payloadRoot.Length).TrimStart('\')
            Length = $file.Length
            SHA256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        }
    }
    $manifest = [pscustomobject]@{
        FormatVersion = 1
        ArtifactKind  = $Kind
        CreatedUtc    = [DateTime]::UtcNow.ToString('o')
        Files         = @($manifestEntries)
    }
    $manifestPath = Join-Path $payloadRoot 'TESTLAB-MANIFEST.json'
    $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    $zipPath = Join-Path $RunDirectory 'payload.zip'
    Compress-Archive -Path (Join-Path $payloadRoot '*') -DestinationPath $zipPath -CompressionLevel Optimal
    return $zipPath
}

function Assert-EicarTestRunnerPublish {
    param([Parameter(Mandatory = $true)][string]$PublishPath)

    $publishPath = [IO.Path]::GetFullPath($PublishPath)
    if (-not (Test-Path -LiteralPath $publishPath -PathType Container)) {
        throw "EICAR runner publish directory does not exist: '$publishPath'."
    }

    $requiredFiles = @(
        'TestLabEicarRunner.exe',
        'TestLabEicarRunner.runtimeconfig.json',
        'TestLabEicarRunner.deps.json',
        'coreclr.dll',
        'hostfxr.dll',
        'hostpolicy.dll',
        'clrjit.dll',
        'System.Private.CoreLib.dll',
        'Relay.Tests.dll',
        'Relay.App.dll',
        'Relay.Core.dll',
        'Relay.Infrastructure.dll',
        'Relay.GameProfiles.dll'
    )
    foreach ($requiredFile in $requiredFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $publishPath $requiredFile) -PathType Leaf)) {
            throw "Self-contained EICAR runner publish is missing required file '$requiredFile'."
        }
    }

    $runtimeConfigPath = Join-Path $publishPath 'TestLabEicarRunner.runtimeconfig.json'
    $runtimeConfig = Get-Content -LiteralPath $runtimeConfigPath -Raw | ConvertFrom-Json
    $includedFrameworks = @($runtimeConfig.runtimeOptions.includedFrameworks | Where-Object {
        $_.name -eq 'Microsoft.NETCore.App'
    })
    if ($includedFrameworks.Count -ne 1 -or
        $includedFrameworks[0].version -notlike '10.*' -or
        $runtimeConfig.runtimeOptions.PSObject.Properties['framework'] -or
        $runtimeConfig.runtimeOptions.PSObject.Properties['frameworks']) {
        throw 'The EICAR runner runtimeconfig is not self-contained for .NET 10.'
    }

    $depsPath = Join-Path $publishPath 'TestLabEicarRunner.deps.json'
    $deps = Get-Content -LiteralPath $depsPath -Raw | ConvertFrom-Json
    if ($deps.runtimeTarget.name -ne '.NETCoreApp,Version=v10.0/win-x64') {
        throw "The EICAR runner dependency manifest targets an unexpected runtime: '$($deps.runtimeTarget.name)'."
    }

    $runner = Join-Path $publishPath 'TestLabEicarRunner.exe'
    $stream = [IO.File]::OpenRead($runner)
    $reader = [IO.BinaryReader]::new($stream)
    try {
        $stream.Position = 0x3c
        $peOffset = $reader.ReadInt32()
        if ($peOffset -lt 0 -or $peOffset -gt ($stream.Length - 6)) {
            throw 'The EICAR runner executable has an invalid PE header offset.'
        }
        $stream.Position = $peOffset
        if ([BitConverter]::ToString($reader.ReadBytes(4)) -ne '50-45-00-00' -or
            $reader.ReadUInt16() -ne 0x8664) {
            throw 'The EICAR runner executable is not a valid Windows x64 PE.'
        }
    }
    finally {
        $reader.Dispose()
    }

    return $publishPath
}

function New-EicarTestRunner {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$RunDirectory
    )

    $dotnet = (Get-Command dotnet -ErrorAction Stop).Source
    $project = Join-Path $Root 'eng\TestLabEicarRunner\TestLabEicarRunner.csproj'
    $publishPath = Join-Path $RunDirectory 'eicar-runner-publish'
    New-Item -ItemType Directory -Path $publishPath -Force | Out-Null
    Invoke-CheckedProcess -FilePath $dotnet -Arguments @(
        'build', $project,
        '--configuration', 'Release',
        '--runtime', 'win-x64',
        '--self-contained', 'true',
        '-p:RuntimeIdentifier=win-x64',
        '-p:SelfContained=true',
        '-p:DebugType=None',
        '-p:DebugSymbols=false'
    ) -Step 'Host self-contained win-x64 EICAR test runner build' | Out-Host
    Invoke-CheckedProcess -FilePath $dotnet -Arguments @(
        'publish', $project,
        '--configuration', 'Release',
        '--runtime', 'win-x64',
        '--self-contained', 'true',
        '-p:RuntimeIdentifier=win-x64',
        '-p:SelfContained=true',
        '--no-build',
        '--no-restore',
        '-p:BuildProjectReferences=false',
        '--output', $publishPath,
        '-p:PublishSingleFile=false',
        '-p:DebugType=None',
        '-p:DebugSymbols=false'
    ) -Step 'Host self-contained win-x64 EICAR test runner publish with full runtime directory' | Out-Host

    return Assert-EicarTestRunnerPublish -PublishPath $publishPath
}

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
}
else {
    $repositoryRoot = [IO.Path]::GetFullPath($RepositoryRoot)
}
if ($GuestRoot -ne 'C:\RelayTestLab') {
    throw "GuestRoot is fixed to the user-provided isolated folder C:\RelayTestLab."
}
if ($ConfirmCleanCheckpointApplied -and $UseCurrentTestBaseline) {
    throw 'Choose either the confirmed clean checkpoint or the current unverified baseline, not both.'
}
if ($UseCurrentTestBaseline -and -not ($StageTestAssets -or $StartOfflineSuite -or $InspectBaseline)) {
    throw 'The current unverified baseline is permitted only for asset staging and the fixed offline suite, not installer or EICAR operations.'
}
if (-not $InspectBaseline -and -not $ConfirmCleanCheckpointApplied -and -not $UseCurrentTestBaseline) {
    throw 'Confirm the clean checkpoint or explicitly select the current unverified baseline for eligible tests.'
}
if ($InspectBaseline -and ($StageTestAssets -or $StartOfflineSuite -or $RunEicarTests -or $SkipHostBuild -or
    -not [string]::IsNullOrWhiteSpace($ArtifactPath))) {
    throw '-InspectBaseline is read-only and cannot be combined with a test or staging operation.'
}
if (-not $ConfirmNoHostDriveRedirection) {
    throw 'Inspect VMConnect/Enhanced Session settings and confirm that no host drives or folders are redirected/shared before testing.'
}
if (-not $ConfirmOnlyDisposableGuestDisks) {
    throw 'Confirm that the VM uses only disposable guest VHD/VHDX checkpoint disks and no host or other-VM disk is attached/shared.'
}
$python = $null
if (-not $DeferHostSQLiteVerification -and -not $StageTestAssets -and -not $StartOfflineSuite -and -not $InspectBaseline) {
    $python = Get-Command python -ErrorAction Stop
    $pythonVersion = & $python.Source --version 2>&1
    if ($LASTEXITCODE -ne 0 -or ($pythonVersion -join ' ') -notmatch '^Python 3\.') {
        throw 'Python 3 is required on the host for read-only SQLite result verification.'
    }
}
if ($StageTestAssets) {
    if ([string]::IsNullOrWhiteSpace($TestAssetSet)) {
        throw '-StageTestAssets requires a fixed -TestAssetSet.'
    }
    if ($SkipHostBuild -or $StartOfflineSuite -or $RunEicarTests -or
        -not [string]::IsNullOrWhiteSpace($ArtifactPath) -or
        -not [string]::IsNullOrWhiteSpace($EicarRunnerPublishPath) -or
        -not [string]::IsNullOrWhiteSpace($ScenarioRunnerPublishPath)) {
        throw '-StageTestAssets cannot be combined with app artifacts, build options or EICAR execution.'
    }
}
elseif (-not [string]::IsNullOrWhiteSpace($TestAssetSet)) {
    throw '-TestAssetSet is only accepted together with -StageTestAssets.'
}
if ($StartOfflineSuite) {
    if ($StageTestAssets -or $RunEicarTests -or
        -not [string]::IsNullOrWhiteSpace($ArtifactPath) -or
        -not [string]::IsNullOrWhiteSpace($EicarRunnerPublishPath)) {
        throw '-StartOfflineSuite cannot be combined with application artifacts or EICAR runner options.'
    }
    if ([string]::IsNullOrWhiteSpace($ScenarioRunnerPublishPath) -or
        [string]::IsNullOrWhiteSpace($ShieldAssetRunId) -or
        [string]::IsNullOrWhiteSpace($WalkiAssetRunId) -or
        [string]::IsNullOrWhiteSpace($UpdatesAssetRunId)) {
        throw '-StartOfflineSuite requires the fixed self-contained runner and successful staged SHIELD, WALKI and UPDATES run IDs.'
    }
}
elseif (-not [string]::IsNullOrWhiteSpace($ScenarioRunnerPublishPath) -or
    -not [string]::IsNullOrWhiteSpace($ShieldAssetRunId) -or
    -not [string]::IsNullOrWhiteSpace($WalkiAssetRunId) -or
    -not [string]::IsNullOrWhiteSpace($UpdatesAssetRunId)) {
    throw 'Scenario runner paths and staged run IDs are only accepted with -StartOfflineSuite.'
}
if (-not $StageTestAssets -and -not $StartOfflineSuite -and $SkipHostBuild -and [string]::IsNullOrWhiteSpace($ArtifactPath)) {
    throw '-SkipHostBuild requires an explicit -ArtifactPath.'
}
if (-not [string]::IsNullOrWhiteSpace($EicarRunnerPublishPath) -and -not $RunEicarTests) {
    throw '-EicarRunnerPublishPath requires -RunEicarTests.'
}
if ($RunEicarTests -and -not [string]::IsNullOrWhiteSpace($EicarRunnerPublishPath)) {
    $EicarRunnerPublishPath = [IO.Path]::GetFullPath($EicarRunnerPublishPath)
}
if (-not $SkipHostBuild -and -not [string]::IsNullOrWhiteSpace($ArtifactPath)) {
    throw 'Use -ArtifactPath together with -SkipHostBuild, or omit it to build the Release publish.'
}

$hyperVReport = Assert-HyperVIsolation -Name $VmName -NoHostRedirectionConfirmed ([bool]$ConfirmNoHostDriveRedirection) -DisposableDisksConfirmed ([bool]$ConfirmOnlyDisposableGuestDisks)
$baselineState = if ($ConfirmCleanCheckpointApplied) { 'OperatorConfirmedCleanCheckpoint' } else { 'CurrentStateCleanlinessUnknown' }
$hyperVReport | Add-Member -NotePropertyName BaselineState -NotePropertyValue $baselineState
$ownsSession = $false
if (-not $Session) {
    if (-not $Credential) {
        $Credential = Get-Credential -Message "Credentials for PowerShell Direct to '$VmName' (not saved)"
    }
    $Session = New-PSSession -VMName $VmName -Credential $Credential -ErrorAction Stop
    $ownsSession = $true
}
if ($Session.State -ne 'Opened') {
    throw "The supplied PowerShell session is not open (state: $($Session.State))."
}
if ($Session.ComputerName -and
    $Session.ComputerName -notin @($VmName, $ExpectedGuestName, 'localhost')) {
    throw "The supplied session targets '$($Session.ComputerName)', not the configured test VM."
}

if ($InspectBaseline) {
    try {
        $observation = Invoke-Command -Session $Session -ErrorAction Stop -ScriptBlock {
            $computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
            $os = Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop
            $defender = Get-MpComputerStatus -ErrorAction Stop
            [pscustomobject]@{
                ComputerName = $computer.Name
                Caption = $os.Caption
                BuildNumber = [int]$os.BuildNumber
                Architecture = $os.OSArchitecture
                AMServiceEnabled = [bool]$defender.AMServiceEnabled
                AntivirusEnabled = [bool]$defender.AntivirusEnabled
                RealTimeProtectionEnabled = [bool]$defender.RealTimeProtectionEnabled
                AntivirusSignatureVersion = [string]$defender.AntivirusSignatureVersion
            }
        }
        if ($observation.ComputerName -ne $ExpectedGuestName -or
            $observation.Caption -notmatch 'Windows 11' -or
            $observation.Architecture -notmatch '64' -or
            [int]$observation.BuildNumber -lt 26200) {
            throw 'Guest identity, OS, architecture or build did not match the test lab requirements.'
        }
        if (-not $observation.AMServiceEnabled -or -not $observation.AntivirusEnabled -or
            -not $observation.RealTimeProtectionEnabled) {
            throw 'Microsoft Defender service, antivirus and real-time protection must all be active.'
        }
        return [pscustomobject]@{
            Result = 'PASS'
            Scope = 'CurrentIsolationAndDefenderOnly'
            BaselineState = $baselineState
            CleanInstallationVerified = $false
            CheckpointRestored = $false
            VmConfiguration = $hyperVReport
            GuestObservation = $observation
            ObservedUtc = [DateTime]::UtcNow.ToString('o')
        }
    }
    finally {
        if ($ownsSession) { Remove-PSSession -Session $Session -ErrorAction Stop }
    }
}

$guestRunnerIdentity = $null
if ($StartOfflineSuite) {
    if (-not $RunnerSession -or $RunnerSession.State -ne 'Opened') {
        throw 'StartOfflineSuite requires a separate open non-administrator -RunnerSession.'
    }
    if ($RunnerSession.ComputerName -and
        $RunnerSession.ComputerName -notin @($VmName, $ExpectedGuestName, 'localhost')) {
        throw "The supplied RunnerSession targets '$($RunnerSession.ComputerName)', not the configured test VM."
    }
    $guestRunnerIdentity = Invoke-Command -Session $RunnerSession -ErrorAction Stop -ScriptBlock {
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
    if ($guestRunnerIdentity.ComputerName -ne $ExpectedGuestName -or
        [bool]$guestRunnerIdentity.IsAdministrator -or
        [string]::IsNullOrWhiteSpace([string]$guestRunnerIdentity.Sid)) {
        throw 'RunnerSession must target RELAY-TEST-LAB under a verified non-administrator guest identity.'
    }
    if ($RunId -notmatch '^Relay1640-\d{8}-\d{6}-[a-f0-9]{8}$') {
        throw 'StartOfflineSuite requires a valid caller-generated RunId for communication recovery.'
    }
}
elseif (-not [string]::IsNullOrWhiteSpace($RunId)) {
    throw '-RunId is only accepted with -StartOfflineSuite.'
}
$runId = if ($StartOfflineSuite) {
    $RunId
}
else {
    'Relay1640-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
}
$artifactRoot = Join-Path $repositoryRoot "artifacts\testlab\$runId"
if (Test-Path -LiteralPath $artifactRoot) {
    throw "RunId already exists and cannot be reused for a new test run: '$runId'."
}
$hostReportRoot = Join-Path $artifactRoot 'collected'
$relativeReportRoot = Join-Path (Join-Path 'artifacts\testlab' $runId) 'collected'
New-Item -ItemType Directory -Path $hostReportRoot -Force | Out-Null
$guestRunRoot = Join-Path $GuestRoot "Runs\$runId"
$guestPayloadRoot = Join-Path $guestRunRoot 'payload'
$guestReportsRoot = Join-Path $guestRunRoot 'reports'
$guestRun = $null
$guestRunOutput = @()
$testResult = $null
$sqliteResult = $null
$guestFailure = $null

try {
    $guestIdentity = Invoke-Command -Session $Session -ErrorAction Stop -ScriptBlock {
        Set-StrictMode -Version Latest
        $computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $os = Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop
        $defender = Get-MpComputerStatus -ErrorAction Stop
        [pscustomobject]@{
            ComputerName = $computer.Name
            Caption      = $os.Caption
            Version      = $os.Version
            BuildNumber  = [int]$os.BuildNumber
            Architecture = (Get-CimInstance -ClassName Win32_OperatingSystem).OSArchitecture
            DefenderServiceEnabled = [bool]$defender.AMServiceEnabled
            DefenderAntivirusEnabled = [bool]$defender.AntivirusEnabled
            DefenderRealTimeEnabled = [bool]$defender.RealTimeProtectionEnabled
        }
    }
    if ($guestIdentity.ComputerName -ne $ExpectedGuestName) {
        throw "Guest identity mismatch: expected '$ExpectedGuestName', received '$($guestIdentity.ComputerName)'."
    }
    if ($guestIdentity.Caption -notmatch 'Windows 11' -or
        $guestIdentity.Architecture -notmatch '64') {
        throw "Unsupported guest OS/architecture: '$($guestIdentity.Caption)', '$($guestIdentity.Architecture)'."
    }
    if ([int]$guestIdentity.BuildNumber -lt 26200) {
        throw "Guest Windows build $($guestIdentity.BuildNumber) is below the documented 26200 baseline."
    }
    if (-not $guestIdentity.DefenderServiceEnabled -or -not $guestIdentity.DefenderAntivirusEnabled -or
        -not $guestIdentity.DefenderRealTimeEnabled) {
        throw 'Microsoft Defender service, antivirus and real-time protection must all be active.'
    }

    if ($StageTestAssets) {
        try {
            return Invoke-TestAssetStage `
                -Root $repositoryRoot `
                -RunId $runId `
                -AssetSet $TestAssetSet `
                -GuestRoot $GuestRoot `
                -Session $Session `
                -HyperVReport $hyperVReport `
                -GuestIdentity $guestIdentity `
                -HostReportRoot $hostReportRoot `
                -RelativeReportRoot $relativeReportRoot
        }
        catch {
            $failedStageReport = [pscustomobject]@{
                RunId = $runId
                Result = 'FAIL'
                Operation = 'StageTestAssets'
                TestAssetSet = $TestAssetSet
                IsolationVerified = [bool]$hyperVReport.IsolationVerified
                GuestIdentity = $guestIdentity
                BaselineState = [string]$hyperVReport.BaselineState
                GuestDestination = Join-Path (Join-Path (Join-Path $GuestRoot 'TestInputs') $TestAssetSet) $runId
                Failure = $_.Exception.ToString()
                ExecutedGameOrModCode = $false
                CompletedUtc = [DateTime]::UtcNow.ToString('o')
                ReportDirectory = $relativeReportRoot
            }
            $failedStageReport | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $hostReportRoot 'host-report.json') -Encoding UTF8
            throw "Test asset staging failed. Evidence: '$relativeReportRoot'. Details: $($_.Exception.Message)"
        }
    }

    if ($StartOfflineSuite) {
        return Invoke-TestLabOfflineSuite `
            -Root $repositoryRoot `
            -RunId $runId `
            -GuestRoot $GuestRoot `
            -Session $Session `
            -RunnerSession $RunnerSession `
            -HyperVReport $hyperVReport `
            -GuestIdentity $guestIdentity `
            -GuestRunnerIdentity $guestRunnerIdentity `
            -HostReportRoot $hostReportRoot `
            -RelativeReportRoot $relativeReportRoot `
            -RunnerPublishPath $ScenarioRunnerPublishPath `
            -ShieldRunId $ShieldAssetRunId `
            -WalkiRunId $WalkiAssetRunId `
            -UpdatesRunId $UpdatesAssetRunId
    }

    if ($SkipHostBuild) {
        $resolvedArtifact = (Resolve-Path -LiteralPath $ArtifactPath -ErrorAction Stop).Path
        if ($ArtifactKind -eq 'Publish' -and
            -not (Test-Path -LiteralPath (Join-Path $resolvedArtifact 'Relay.App.exe') -PathType Leaf)) {
            throw "Publish artifact must be a directory containing Relay.App.exe: '$resolvedArtifact'."
        }
        if ($ArtifactKind -eq 'Installer' -and
            -not (Test-Path -LiteralPath $resolvedArtifact -PathType Leaf)) {
            throw "Installer artifact must be a file: '$resolvedArtifact'."
        }
    }
    else {
        $resolvedArtifact = New-HostArtifact -Root $repositoryRoot -RunId $runId
    }

    $zipPath = New-PayloadArchive -SourcePath $resolvedArtifact -Kind $ArtifactKind -RunDirectory $artifactRoot -Root $repositoryRoot -IncludeEicarTestRunner ([bool]$RunEicarTests) -EicarTestRunnerPublishPath $EicarRunnerPublishPath

    Invoke-Command -Session $Session -ArgumentList $GuestRoot, $guestRunRoot -ErrorAction Stop -ScriptBlock {
        param($root, $runRoot)
        Set-StrictMode -Version Latest
        $null = New-Item -ItemType Directory -Path $root -Force
        $null = New-Item -ItemType Directory -Path $runRoot -Force
        $null = New-Item -ItemType Directory -Path (Join-Path $runRoot 'reports') -Force
    }
    Copy-Item -ToSession $Session -Path $zipPath -Destination (Join-Path $guestRunRoot 'payload.zip') -ErrorAction Stop

    $guestPreparation = Invoke-Command -Session $Session -ArgumentList $guestRunRoot, $guestPayloadRoot -ErrorAction Stop -ScriptBlock {
        param($runRoot, $payloadRoot)
        Set-StrictMode -Version Latest
        $archive = Join-Path $runRoot 'payload.zip'
        Expand-Archive -LiteralPath $archive -DestinationPath $payloadRoot -Force
        $manifestPath = Join-Path $payloadRoot 'TESTLAB-MANIFEST.json'
        if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
            throw 'Transferred payload manifest is missing.'
        }
        $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        $verified = 0
        foreach ($entry in $manifest.Files) {
            $target = [IO.Path]::GetFullPath((Join-Path $payloadRoot ([string]$entry.Path)))
            $prefix = [IO.Path]::GetFullPath($payloadRoot) + [IO.Path]::DirectorySeparatorChar
            if (-not $target.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                throw "Manifest path escapes payload directory: '$($entry.Path)'."
            }
            if (-not (Test-Path -LiteralPath $target -PathType Leaf)) {
                throw "Transferred file is missing: '$($entry.Path)'."
            }
            $file = Get-Item -LiteralPath $target
            $hash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
            if ($file.Length -ne [long]$entry.Length -or $hash -ne [string]$entry.SHA256) {
                throw "Transferred file failed size/SHA-256 verification: '$($entry.Path)'."
            }
            $verified++
        }
        [pscustomobject]@{
            ArtifactKind = $manifest.ArtifactKind
            FilesVerified = $verified
            ManifestSHA256 = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash
            VerifiedFiles = @($manifest.Files | ForEach-Object {
                [pscustomobject]@{ Path = $_.Path; Length = $_.Length; SHA256 = $_.SHA256 }
            })
        }
    }

    try {
        $requiredRunnerPayloads = @(
            'eicar-runner\TestLabEicarRunner.exe',
            'eicar-runner\TestLabEicarRunner.runtimeconfig.json',
            'eicar-runner\TestLabEicarRunner.deps.json',
            'eicar-runner\coreclr.dll',
            'eicar-runner\hostfxr.dll',
            'eicar-runner\hostpolicy.dll',
            'eicar-runner\clrjit.dll',
            'eicar-runner\System.Private.CoreLib.dll',
            'eicar-runner\Relay.Tests.dll',
            'eicar-runner\Relay.App.dll',
            'eicar-runner\Relay.Core.dll',
            'eicar-runner\Relay.Infrastructure.dll',
            'eicar-runner\Relay.GameProfiles.dll'
        )
        $runnerManifestEntries = @($guestPreparation.VerifiedFiles | Where-Object {
            $_.Path -like 'eicar-runner\*'
        })
        $missingRunnerPayloads = @($requiredRunnerPayloads | Where-Object {
            $requiredPath = $_
            @($runnerManifestEntries | Where-Object { $_.Path -ceq $requiredPath }).Count -ne 1
        })
        if ([bool]$RunEicarTests -ne ($runnerManifestEntries.Count -gt 0) -or
            ($RunEicarTests -and $missingRunnerPayloads.Count -gt 0)) {
            throw "Host EICAR request and complete verified runner payload disagree: requested=$([bool]$RunEicarTests), runner files=$($runnerManifestEntries.Count), missing required files=$($missingRunnerPayloads -join ', ')."
        }

        $guestRunSettingsJson = [pscustomobject]@{
            RunRoot = $guestRunRoot
            PayloadRoot = $guestPayloadRoot
            ReportsRoot = $guestReportsRoot
            ArtifactKind = $ArtifactKind
            RunId = $runId
            RunEicarTests = [bool]$RunEicarTests
            RunEicarTestsParameterBound = [bool]$runEicarTestsParameterBound
        } | ConvertTo-Json -Compress
        $guestRunOutput = @(Invoke-Command -Session $Session -ArgumentList $guestRunSettingsJson -ErrorAction Stop -ScriptBlock {
        param($settingsJson)
        $ErrorActionPreference = 'Stop'
        Set-StrictMode -Version Latest
        $settings = ConvertFrom-Json -InputObject $settingsJson
        $runRoot = [string]$settings.RunRoot
        $payloadRoot = [string]$settings.PayloadRoot
        $reportsRoot = [string]$settings.ReportsRoot
        $kind = [string]$settings.ArtifactKind
        $id = [string]$settings.RunId
        $runEicar = [bool]$settings.RunEicarTests
        $runEicarBound = [bool]$settings.RunEicarTestsParameterBound
        if (-not $runEicarBound -and $runEicar) {
            throw 'Host settings are inconsistent: EICAR is enabled although the switch was not bound.'
        }
        try {
        $guestName = (Get-CimInstance Win32_ComputerSystem).Name
        $interactiveUser = (Get-CimInstance Win32_ComputerSystem).UserName
        if ([string]::IsNullOrWhiteSpace($interactiveUser)) {
            throw 'No interactive desktop user is logged on in the guest; visible app launch cannot be verified.'
        }

        $dataRoot = Join-Path $runRoot 'isolated-data'
        $null = New-Item -ItemType Directory -Path $dataRoot -Force
        $installRoot = Join-Path $runRoot 'installed'
        $setupLog = Join-Path $reportsRoot 'installer.log'
        $installRegistration = $null
        $startMenuShortcut = $null
        $appDirectory = Join-Path $payloadRoot 'app'
        if ($kind -eq 'Installer') {
            $setup = Join-Path $payloadRoot 'RELAY-Setup.exe'
            if (-not (Test-Path -LiteralPath $setup -PathType Leaf)) {
                throw 'Expected installer is absent from the transferred package.'
            }
            $installArguments = @(
                '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-',
                "/DIR=$installRoot", "/LOG=$setupLog"
            )
            $install = Start-Process -FilePath $setup -ArgumentList $installArguments -PassThru -Wait
            if ($install.ExitCode -ne 0) {
                throw "Installer exit code was $($install.ExitCode)."
            }
            $appDirectory = $installRoot
            $uninstallRoot = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
            $expectedInstallPath = [IO.Path]::GetFullPath($installRoot).TrimEnd([char[]]@('\', '/'))
            $installRegistration = Get-ChildItem -LiteralPath $uninstallRoot -ErrorAction Stop |
                ForEach-Object {
                    $entry = Get-ItemProperty -LiteralPath $_.PSPath -ErrorAction Stop
                    if ($entry.DisplayName -eq 'RELAY 16.4.0' -and
                        -not [string]::IsNullOrWhiteSpace($entry.InstallLocation) -and
                        [IO.Path]::GetFullPath($entry.InstallLocation).TrimEnd([char[]]@('\', '/')) -eq $expectedInstallPath) {
                        [pscustomobject]@{ Key = $_.Name; DisplayName = $entry.DisplayName; InstallLocation = $entry.InstallLocation }
                    }
                } | Select-Object -First 1
            if (-not $installRegistration) {
                throw 'The expected per-user uninstall registration was not created for this isolated installation.'
            }
            $startMenuRoot = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
            $shell = New-Object -ComObject WScript.Shell
            $startMenuShortcut = Get-ChildItem -LiteralPath $startMenuRoot -Filter 'RELAY.lnk' -Recurse -File -ErrorAction Stop |
                Where-Object { [string]::Equals($shell.CreateShortcut($_.FullName).TargetPath, (Join-Path $installRoot 'Relay.App.exe'), [StringComparison]::OrdinalIgnoreCase) } |
                Select-Object -First 1
            if (-not $startMenuShortcut) {
                throw 'The isolated installation did not create its expected Start menu shortcut.'
            }
        }
        $app = Join-Path $appDirectory 'Relay.App.exe'
        if (-not (Test-Path -LiteralPath $app -PathType Leaf)) {
            throw "Application executable not found: '$app'."
        }

        $launchPath = Join-Path $reportsRoot 'launch.json'
        $exitPath = Join-Path $reportsRoot 'app-exit.json'
        $errorPath = Join-Path $reportsRoot 'launcher-error.txt'
        $closeRequestPath = Join-Path $reportsRoot 'close-request'
        $launcher = @"
`$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
`$process = `$null
try {
    `$env:RELAY_TEST_DATA_ROOT = '$dataRoot'
    `$process = Start-Process -FilePath '$app' -WorkingDirectory '$appDirectory' -PassThru
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class RelayTestLabWindowProbe {
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    public static string[] GetVisibleWindowTitles(int targetProcessId) {
        var titles = new List<string>();
        EnumWindows((hWnd, lParam) => {
            uint processId;
            GetWindowThreadProcessId(hWnd, out processId);
            if (processId == (uint)targetProcessId && IsWindowVisible(hWnd)) {
                var text = new StringBuilder(512);
                GetWindowText(hWnd, text, text.Capacity);
                titles.Add(text.ToString());
            }
            return true;
        }, IntPtr.Zero);
        return titles.ToArray();
    }
}
'@
    `$windowDeadline = (Get-Date).AddSeconds(75)
    `$titles = @()
    while ((Get-Date) -lt `$windowDeadline -and -not `$process.HasExited) {
        `$titles = @([RelayTestLabWindowProbe]::GetVisibleWindowTitles(`$process.Id))
        if (`$titles | Where-Object { `$_ -match 'Relay' }) { break }
        Start-Sleep -Seconds 1
    }
    if (-not (`$titles | Where-Object { `$_ -match 'Relay' })) {
        throw 'No visible Relay window was found in the interactive desktop session.'
    }
    [pscustomobject]@{ ProcessId = `$process.Id; VisibleWindowTitles = `$titles; StartedUtc = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath '$launchPath' -Encoding UTF8
    while (-not `$process.HasExited) {
        if (Test-Path -LiteralPath '$closeRequestPath') {
            `$null = `$process.CloseMainWindow()
            break
        }
        Start-Sleep -Seconds 1
    }
    if (-not `$process.HasExited -and -not `$process.WaitForExit(30000)) {
        throw 'Relay did not close gracefully within 30 seconds.'
    }
    [pscustomobject]@{ ExitCode = `$process.ExitCode; ExitedUtc = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json | Set-Content -LiteralPath '$exitPath' -Encoding UTF8
}
catch {
    if (`$process -and -not `$process.HasExited) {
        `$null = `$process.CloseMainWindow()
        `$null = `$process.WaitForExit(15000)
    }
    `$_.Exception.ToString() | Set-Content -LiteralPath '$errorPath' -Encoding UTF8
    throw
}
"@
        $encodedCommand = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($launcher))
        $action = New-ScheduledTaskAction -Execute (Join-Path $PSHOME 'powershell.exe') -Argument "-NoProfile -EncodedCommand $encodedCommand"
        $principal = New-ScheduledTaskPrincipal -UserId $interactiveUser -LogonType Interactive -RunLevel Limited
        $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable
        $taskName = "RelayTestLab-$id"
        Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Settings $settings -Force | Out-Null
        try {
            $null = Start-ScheduledTask -TaskName $taskName
            $deadline = (Get-Date).AddSeconds(75)
            $launch = $null
            $database = Join-Path $dataRoot 'relay.db'
            while ((Get-Date) -lt $deadline) {
                if (Test-Path -LiteralPath $errorPath) {
                    throw (Get-Content -LiteralPath $errorPath -Raw)
                }
                if (Test-Path -LiteralPath $launchPath) {
                    $launch = Get-Content -LiteralPath $launchPath -Raw | ConvertFrom-Json
                    if ((Test-Path -LiteralPath $database -PathType Leaf) -and
                        ($launch.VisibleWindowTitles | Where-Object { $_ -match 'Relay' })) {
                        break
                    }
                    $process = Get-Process -Id ([int]$launch.ProcessId) -ErrorAction SilentlyContinue
                    if (-not $process) {
                        throw 'Relay exited before a visible window and app-created database were verified.'
                    }
                }
                Start-Sleep -Seconds 1
            }
            if (-not $launch -or -not (Test-Path -LiteralPath $database -PathType Leaf) -or
                -not ($launch.VisibleWindowTitles | Where-Object { $_ -match 'Relay' })) {
                throw 'Timed out waiting for the visible Relay window and app-created database.'
            }

            $databaseInfo = Get-Item -LiteralPath $database
            Set-Content -LiteralPath $closeRequestPath -Value 'close' -Encoding ASCII
            $closeDeadline = (Get-Date).AddSeconds(35)
            while (-not (Test-Path -LiteralPath $exitPath -PathType Leaf) -and (Get-Date) -lt $closeDeadline) {
                Start-Sleep -Milliseconds 500
            }
            if (-not (Test-Path -LiteralPath $exitPath -PathType Leaf)) {
                throw 'The interactive launcher did not record a graceful app exit.'
            }
            $appExit = Get-Content -LiteralPath $exitPath -Raw | ConvertFrom-Json
            if ([int]$appExit.ExitCode -ne 0) {
                throw "Relay exit code was $($appExit.ExitCode)."
            }

            $defender = $null
            try {
                $status = Get-MpComputerStatus -ErrorAction Stop
                $defender = [pscustomobject]@{
                    AMServiceEnabled = $status.AMServiceEnabled
                    AntivirusEnabled = $status.AntivirusEnabled
                    RealTimeProtectionEnabled = $status.RealTimeProtectionEnabled
                    AntivirusSignatureVersion = $status.AntivirusSignatureVersion
                    AntivirusSignatureLastUpdated = $status.AntivirusSignatureLastUpdated
                }
            }
            catch {
                $defender = [pscustomobject]@{ Status = 'Unavailable'; Detail = $_.Exception.Message }
            }

            $report = [pscustomobject]@{
                RunId = $id
                Result = if ($kind -eq 'Installer') {
                    'APP_SMOKE_PASS_UNINSTALL_PENDING'
                }
                elseif ($runEicar) {
                    'APP_SMOKE_PASS_EICAR_PENDING'
                }
                else {
                    'PASS'
                }
                GuestComputerName = $guestName
                InteractiveSessionVerified = $true
                OS = (Get-CimInstance Win32_OperatingSystem | Select-Object Caption, Version, BuildNumber, OSArchitecture)
                DefenderReadOnlyStatus = $defender
                ArtifactKind = $kind
                ApplicationPath = $app
                AppProcessId = [int]$launch.ProcessId
                VisibleWindowTitles = @($launch.VisibleWindowTitles)
                DatabasePath = $database
                DatabaseBytes = $databaseInfo.Length
                AppExitCode = [int]$appExit.ExitCode
                InstallerExitCode = if ($kind -eq 'Installer') { [int]$install.ExitCode } else { $null }
                UninstallerExitCode = $null
                UninstallRegistration = $installRegistration
                UninstallRegistrationRemoved = if ($kind -eq 'Installer') { $false } else { $null }
                StartMenuShortcut = if ($startMenuShortcut) { $startMenuShortcut.Name } else { $null }
                StartMenuShortcutRemoved = if ($kind -eq 'Installer') { $false } else { $null }
                EicarTestsRequested = [bool]$runEicar
                EicarTestsParameterBound = [bool]$runEicarBound
                EicarRunner = $null
                CompletedUtc = [DateTime]::UtcNow.ToString('o')
            }
            $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $reportsRoot 'guest-report.json') -Encoding UTF8
        }
        finally {
            $null = Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
        }

        if ($kind -eq 'Installer') {
            $uninstaller = Join-Path $installRoot 'unins000.exe'
            if (-not (Test-Path -LiteralPath $uninstaller -PathType Leaf)) {
                throw 'Installed uninstaller is missing.'
            }
            $uninstallLog = Join-Path $reportsRoot 'uninstaller.log'
            $uninstall = Start-Process -FilePath $uninstaller -ArgumentList @(
                '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-',
                "/LOG=$uninstallLog"
            ) -PassThru -Wait
            if ($uninstall.ExitCode -ne 0) {
                throw "Uninstaller exit code was $($uninstall.ExitCode)."
            }
            if (Test-Path -LiteralPath $installRoot) {
                throw 'Install directory remained after uninstallation.'
            }
            $remainingRegistration = Get-ChildItem -LiteralPath $uninstallRoot -ErrorAction Stop |
                ForEach-Object {
                    $entry = Get-ItemProperty -LiteralPath $_.PSPath -ErrorAction Stop
                    if ($entry.DisplayName -eq 'RELAY 16.4.0' -and
                        -not [string]::IsNullOrWhiteSpace($entry.InstallLocation) -and
                        [IO.Path]::GetFullPath($entry.InstallLocation).TrimEnd([char[]]@('\', '/')) -eq $expectedInstallPath) {
                        $_.Name
                    }
                } | Select-Object -First 1
            if ($remainingRegistration) {
                throw 'The uninstall registration remained after uninstall.'
            }
            if (Test-Path -LiteralPath $startMenuShortcut.FullName) {
                throw 'The Start menu shortcut remained after uninstall.'
            }
            $report.InstallerExitCode = [int]$install.ExitCode
            $report.UninstallerExitCode = [int]$uninstall.ExitCode
            $report.Result = if ($runEicar) { 'APP_INSTALL_UNINSTALL_PASS_EICAR_PENDING' } else { 'PASS' }
            $report.UninstallRegistrationRemoved = $true
            $report.StartMenuShortcutRemoved = $true
            $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $reportsRoot 'guest-report.json') -Encoding UTF8
        }

        $runner = Join-Path $payloadRoot 'eicar-runner\TestLabEicarRunner.exe'
        $runnerTransferred = Test-Path -LiteralPath $runner -PathType Leaf
        if ($runEicar -ne $runnerTransferred) {
            throw "EICAR request/payload mismatch in guest: requested=$runEicar, runner-present=$runnerTransferred."
        }
        if ($runEicar) {
            $requiredRunnerFiles = @(
                'TestLabEicarRunner.exe',
                'TestLabEicarRunner.runtimeconfig.json',
                'TestLabEicarRunner.deps.json',
                'coreclr.dll',
                'hostfxr.dll',
                'hostpolicy.dll',
                'clrjit.dll',
                'System.Private.CoreLib.dll',
                'Relay.Tests.dll',
                'Relay.App.dll',
                'Relay.Core.dll',
                'Relay.Infrastructure.dll',
                'Relay.GameProfiles.dll'
            )
            $missingRunnerFiles = @($requiredRunnerFiles | Where-Object {
                -not (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $runner) $_) -PathType Leaf)
            })
            if ($missingRunnerFiles.Count -gt 0) {
                throw "Transferred EICAR runner is missing required runtime or RELAY dependency files: $($missingRunnerFiles -join ', ')."
            }

            $runtimeConfigPath = Join-Path (Split-Path -Parent $runner) 'TestLabEicarRunner.runtimeconfig.json'
            $runnerRuntimeConfig = Get-Content -LiteralPath $runtimeConfigPath -Raw | ConvertFrom-Json
            $includedFrameworks = @($runnerRuntimeConfig.runtimeOptions.includedFrameworks | Where-Object {
                $_.name -eq 'Microsoft.NETCore.App'
            })
            if ($includedFrameworks.Count -ne 1 -or
                $includedFrameworks[0].version -notlike '10.*' -or
                $runnerRuntimeConfig.runtimeOptions.PSObject.Properties['framework'] -or
                $runnerRuntimeConfig.runtimeOptions.PSObject.Properties['frameworks']) {
                throw 'Transferred EICAR runner runtimeconfig is not self-contained for .NET 10.'
            }
            $runnerDeps = Get-Content -LiteralPath (Join-Path (Split-Path -Parent $runner) 'TestLabEicarRunner.deps.json') -Raw | ConvertFrom-Json
            if ($runnerDeps.runtimeTarget.name -ne '.NETCoreApp,Version=v10.0/win-x64') {
                throw "Transferred EICAR runner targets an unexpected runtime: '$($runnerDeps.runtimeTarget.name)'."
            }

            $report.EicarRunner = [pscustomobject]@{
                ExecutablePath = $runner
                RuntimeIdentifier = 'win-x64'
                SelfContained = $true
                RuntimeConfigPath = $runtimeConfigPath
                IncludedFrameworks = $includedFrameworks
                DependencyRuntimeTarget = $runnerDeps.runtimeTarget.name
                RequiredFiles = $requiredRunnerFiles
            }
            $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $reportsRoot 'guest-report.json') -Encoding UTF8

            $testRoot = Join-Path $runRoot 'eicar-tests'
            $null = New-Item -ItemType Directory -Path $testRoot -Force
            $previousDataRoot = $env:RELAY_TEST_DATA_ROOT
            $previousTemp = $env:TEMP
            $previousTmp = $env:TMP
            $env:RELAY_TEST_DATA_ROOT = Join-Path $testRoot 'data'
            $env:TEMP = Join-Path $testRoot 'temp'
            $env:TMP = $env:TEMP
            $null = New-Item -ItemType Directory -Path $env:RELAY_TEST_DATA_ROOT -Force
            $null = New-Item -ItemType Directory -Path $env:TEMP -Force
            $runnerReportPath = Join-Path $reportsRoot 'eicar-report.json'
            $testLog = Join-Path $reportsRoot 'eicar-runner.log'
            Push-Location -LiteralPath $testRoot
            try {
                & $runner --report $runnerReportPath *> $testLog
                $testExit = $LASTEXITCODE
            }
            finally {
                Pop-Location
                if ($null -eq $previousDataRoot) { Remove-Item Env:\RELAY_TEST_DATA_ROOT -ErrorAction SilentlyContinue } else { $env:RELAY_TEST_DATA_ROOT = $previousDataRoot }
                if ($null -eq $previousTemp) { Remove-Item Env:\TEMP -ErrorAction SilentlyContinue } else { $env:TEMP = $previousTemp }
                if ($null -eq $previousTmp) { Remove-Item Env:\TMP -ErrorAction SilentlyContinue } else { $env:TMP = $previousTmp }
            }
            if ($testExit -ne 0) {
                throw "Guest EICAR tests failed with exit code $testExit. Review eicar-runner.log and eicar-report.json."
            }
            if (-not (Test-Path -LiteralPath $runnerReportPath -PathType Leaf)) {
                throw 'The self-contained EICAR runner exited successfully but did not produce its report.'
            }
            $runnerReport = Get-Content -LiteralPath $runnerReportPath -Raw | ConvertFrom-Json
            $runnerTests = @($runnerReport.Tests)
            if ($runnerReport.Result -ne 'PASS' -or
                $runnerReport.RuntimeIdentifier -ne 'win-x64' -or
                $runnerTests.Count -ne 3 -or
                @($runnerTests | Where-Object { $_.Outcome -ne 'PASS' }).Count -gt 0) {
                throw 'The self-contained EICAR runner did not report exactly three passing Windows x64 tests.'
            }
            $report.Result = 'PASS'
            $report.CompletedUtc = [DateTime]::UtcNow.ToString('o')
            $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $reportsRoot 'guest-report.json') -Encoding UTF8
        }

        $dbPath = Join-Path $dataRoot 'relay.db'
        if (-not (Test-Path -LiteralPath $dbPath -PathType Leaf)) {
            throw "App-created database is missing: '$dbPath'."
        }
        $applicationLogs = Join-Path $dataRoot 'logs'
        if (Test-Path -LiteralPath $applicationLogs -PathType Container) {
            $logFiles = @(Get-ChildItem -LiteralPath $applicationLogs -Recurse -File)
            if ($logFiles.Count -gt 0) {
                $collectedLogs = Join-Path $reportsRoot 'application-logs'
                $null = New-Item -ItemType Directory -Path $collectedLogs -Force
                $null = Copy-Item -Path (Join-Path $applicationLogs '*') -Destination $collectedLogs -Recurse -Force
            }
        }
        Compress-Archive -Path (Join-Path $reportsRoot '*') -DestinationPath (Join-Path $runRoot 'reports.zip') -CompressionLevel Optimal -Force
        [pscustomobject]@{
            GuestRunRoot = $runRoot
            ReportsArchive = (Join-Path $runRoot 'reports.zip')
            DatabasePath = $dbPath
            DatabaseBytes = (Get-Item -LiteralPath $dbPath).Length
            EicarTestsRequested = $runEicar
            EicarTestsParameterBound = $runEicarBound
        }
        }
        catch {
            $null = New-Item -ItemType Directory -Path $reportsRoot -Force
            $_.Exception.ToString() | Set-Content -LiteralPath (Join-Path $reportsRoot 'guest-failure.txt') -Encoding UTF8
            throw
        }
        finally {
            if (Test-Path -LiteralPath $reportsRoot -PathType Container) {
                $reportFiles = @(Get-ChildItem -LiteralPath $reportsRoot -Recurse -File)
                if ($reportFiles.Count -gt 0) {
                    Compress-Archive -Path (Join-Path $reportsRoot '*') -DestinationPath (Join-Path $runRoot 'reports.zip') -CompressionLevel Optimal -Force
                }
            }
        }
        })
        $guestRunRecords = @($guestRunOutput | Where-Object {
            $record = $_
            $record -and
                $record.PSObject.Properties['GuestRunRoot'] -and
                $record.PSObject.Properties['ReportsArchive'] -and
                $record.PSObject.Properties['DatabasePath'] -and
                $record.PSObject.Properties['EicarTestsRequested'] -and
                $record.PSObject.Properties['EicarTestsParameterBound']
        })
        if ($guestRunRecords.Count -ne 1) {
            throw "Expected one guest result object, received $($guestRunRecords.Count) structured result objects and $($guestRunOutput.Count) total outputs."
        }
        $guestRun = $guestRunRecords[0]
        if ([bool]$guestRun.EicarTestsRequested -ne [bool]$RunEicarTests -or
            [bool]$guestRun.EicarTestsParameterBound -ne [bool]$runEicarTestsParameterBound) {
            throw 'The guest reported EICAR switch state that does not match the host invocation.'
        }
    }
    catch {
        $guestFailure = $_.Exception.Message
    }

    $guestEvidence = Invoke-Command -Session $Session -ArgumentList $guestRunRoot -ErrorAction Stop -ScriptBlock {
        param($runRoot)
        Set-StrictMode -Version Latest
        $reportsRoot = Join-Path $runRoot 'reports'
        $reportsArchive = Join-Path $runRoot 'reports.zip'
        if (-not (Test-Path -LiteralPath $reportsArchive -PathType Leaf) -and
            (Test-Path -LiteralPath $reportsRoot -PathType Container)) {
            $files = @(Get-ChildItem -LiteralPath $reportsRoot -Recurse -File)
            if ($files.Count -gt 0) {
                Compress-Archive -Path (Join-Path $reportsRoot '*') -DestinationPath $reportsArchive -CompressionLevel Optimal -Force
            }
        }
        $database = Join-Path $runRoot 'isolated-data\relay.db'
        [pscustomobject]@{
            ReportsArchive = if (Test-Path -LiteralPath $reportsArchive -PathType Leaf) { $reportsArchive } else { $null }
            DatabasePath = if (Test-Path -LiteralPath $database -PathType Leaf) { $database } else { $null }
        }
    }
    $expandedReports = Join-Path $hostReportRoot 'reports'
    if ($guestEvidence.ReportsArchive) {
        $reportsArchiveHostPath = Join-Path $hostReportRoot 'guest-reports.zip'
        Copy-Item -FromSession $Session -Path $guestEvidence.ReportsArchive -Destination $reportsArchiveHostPath -ErrorAction Stop
        Expand-Archive -LiteralPath $reportsArchiveHostPath -DestinationPath $expandedReports -Force
    }
    if ($guestEvidence.DatabasePath) {
        $databaseHostPath = Join-Path $hostReportRoot 'relay.db'
        Copy-Item -FromSession $Session -Path $guestEvidence.DatabasePath -Destination $databaseHostPath -ErrorAction Stop
        if ($DeferHostSQLiteVerification) {
            $sqliteResult = [pscustomobject]@{
                Status = 'DEFERRED_TO_UNPRIVILEGED_HOST_PROCESS'
                DatabasePath = $databaseHostPath
            }
        }
        else {
            $sqliteScript = "import json,sqlite3,sys; from pathlib import Path; p=Path(sys.argv[1]).resolve().as_uri()+'?mode=ro'; c=sqlite3.connect(p,uri=True); r=c.execute('pragma integrity_check').fetchone()[0]; f=list(c.execute('pragma foreign_key_check')); t=c.execute('select count(*) from sqlite_master where type=?',('table',)).fetchone()[0]; c.close(); print(json.dumps({'integrity_check':r,'foreign_key_errors':len(f),'table_count':t})); sys.exit(0 if r=='ok' and not f else 1)"
            $sqliteOutput = & $python.Source -c $sqliteScript $databaseHostPath
            if ($LASTEXITCODE -ne 0) {
                throw "Collected SQLite verification failed: $sqliteOutput"
            }
            $sqliteResult = ($sqliteOutput | ConvertFrom-Json)
            if ($sqliteResult.integrity_check -ne 'ok' -or [int]$sqliteResult.foreign_key_errors -ne 0) {
                throw "Collected SQLite checks failed: $sqliteOutput"
            }
            if ([int]$sqliteResult.table_count -ne 35) {
                throw "Unexpected Relay database schema table count: $($sqliteResult.table_count); expected 35 for this 16.4.0 build."
            }
        }
    }
    $testResult = $guestRun
    if ($guestFailure) {
        $failedReport = [pscustomobject]@{
            RunId = $runId
            Result = 'FAIL'
            Failure = $guestFailure
            VmConfiguration = $hyperVReport
            GuestIdentity = $guestIdentity
            Transfer = $guestPreparation
            GuestEvidence = $guestEvidence
            SQLiteReadOnlyVerification = $sqliteResult
            EicarTestsRequested = [bool]$RunEicarTests
            EicarTestsParameterBound = [bool]$runEicarTestsParameterBound
            ReportDirectory = $relativeReportRoot
            CompletedUtc = [DateTime]::UtcNow.ToString('o')
        }
        $failedReport | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $hostReportRoot 'host-report.json') -Encoding UTF8
        throw "Guest test failed: $guestFailure. Collected evidence: '$relativeReportRoot'."
    }
    if (-not $sqliteResult) {
        throw 'Guest smoke did not produce an app-created SQLite database; see collected reports.'
    }

    $hostReport = [pscustomobject]@{
        RunId = $runId
        Result = if ($DeferHostSQLiteVerification) {
            'PASS_PENDING_UNPRIVILEGED_SQLITE_VERIFICATION'
        }
        else {
            'PASS'
        }
        HostOS = 'Windows'
        VmConfiguration = $hyperVReport
        GuestIdentity = $guestIdentity
        Transfer = $guestPreparation
        GuestTest = $testResult
        SQLiteReadOnlyVerification = $sqliteResult
        ArtifactSourceName = Split-Path -Leaf $resolvedArtifact
        ArtifactKind = $ArtifactKind
        EicarTestsRequested = [bool]$RunEicarTests
        EicarTestsParameterBound = [bool]$runEicarTestsParameterBound
        ArtifactSHA256 = if ($ArtifactKind -eq 'Publish') {
            (Get-FileHash -LiteralPath (Join-Path $resolvedArtifact 'Relay.App.exe') -Algorithm SHA256).Hash
        }
        else {
            (Get-FileHash -LiteralPath $resolvedArtifact -Algorithm SHA256).Hash
        }
        ReportDirectory = $relativeReportRoot
        CompletedUtc = [DateTime]::UtcNow.ToString('o')
    }
    $hostReport | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $hostReportRoot 'host-report.json') -Encoding UTF8
    $hostReport
}
finally {
    if ($ownsSession -and $Session) {
        Remove-PSSession -Session $Session -ErrorAction SilentlyContinue
    }
}
