#requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$ReplaceExisting,
    [switch]$SkipEicarOnSharedHost,
    [switch]$SkipRestore,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$')]
    [string]$OutputLabel
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$propsPath = Join-Path $repositoryRoot 'Directory.Build.props'
$props = New-Object System.Xml.XmlDocument
$props.Load($propsPath)

function Get-BuildProperty([string]$Name) {
    $node = $props.SelectSingleNode("/Project/PropertyGroup/$Name")
    if (-not $node -or [string]::IsNullOrWhiteSpace($node.InnerText)) {
        throw "Required build property '$Name' is missing from Directory.Build.props."
    }
    return $node.InnerText.Trim()
}

function Invoke-CheckedCommand {
    param(
        [Parameter(Mandatory = $true)][string]$Executable,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [Parameter(Mandatory = $true)][string]$Step
    )
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Step failed with exit code $LASTEXITCODE."
    }
}

function New-InstallerPayloadManifest {
    param(
        [Parameter(Mandatory = $true)][string]$PublishDirectory,
        [Parameter(Mandatory = $true)][string]$ManifestPath,
        [Parameter(Mandatory = $true)][string]$HashesPath,
        [Parameter(Mandatory = $true)][string]$NoticePath
    )
    $root = [IO.Path]::GetFullPath($PublishDirectory).TrimEnd('\') + '\'
    $rootItem = Get-Item -LiteralPath $PublishDirectory -Force -ErrorAction Stop
    if (-not $rootItem.PSIsContainer -or ($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The published application root must be a regular directory.'
    }
    $entries = @(Get-ChildItem -LiteralPath $PublishDirectory -Recurse -Force -ErrorAction Stop)
    if (@($entries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count -gt 0) {
        throw 'The published application contains a reparse point.'
    }
    $paths = [Collections.Generic.List[string]]::new()
    $hashes = [Collections.Generic.List[string]]::new()
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in @($entries | Where-Object { -not $_.PSIsContainer } | Sort-Object FullName)) {
        $fullPath = [IO.Path]::GetFullPath($entry.FullName)
        if (-not $fullPath.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'The published application contains a file outside its root.'
        }
        $relative = $fullPath.Substring($root.Length)
        if ([string]::IsNullOrWhiteSpace($relative) -or $relative.StartsWith('\') -or
            $relative.Contains(':') -or $relative.Contains('..') -or $relative -match '[\r\n]' -or
            -not $seen.Add($relative)) {
            throw 'The published application contains an unsafe or duplicate relative path.'
        }
        $paths.Add($relative)
        $hashes.Add((Get-FileHash -LiteralPath $fullPath -Algorithm SHA256 -ErrorAction Stop).Hash)
    }
    if ($paths.Count -eq 0) { throw 'The published application is empty.' }
    foreach ($reserved in @('Licenses\THIRD-PARTY-NOTICES.txt', 'unins000.exe', 'unins000.dat')) {
        if (-not $seen.Add($reserved)) {
            throw "The published application conflicts with an installer-owned file: '$reserved'."
        }
    }
    $paths.Add('Licenses\THIRD-PARTY-NOTICES.txt')
    $notice = Get-Item -LiteralPath $NoticePath -Force -ErrorAction Stop
    if ($notice.PSIsContainer -or ($notice.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The third-party notice must be a regular file.'
    }
    $hashes.Add((Get-FileHash -LiteralPath $notice.FullName -Algorithm SHA256 -ErrorAction Stop).Hash)
    [IO.File]::WriteAllLines($ManifestPath, $paths.ToArray(), [Text.UTF8Encoding]::new($true))
    [IO.File]::WriteAllLines($HashesPath, $hashes.ToArray(), [Text.UTF8Encoding]::new($true))
}

function Assert-NoDeveloperPaths {
    param([string]$Directory, [string[]]$Paths)

    $privatePaths = @($Paths) |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
        ForEach-Object { $_, $_.Replace('\', '/') }
    if (-not $privatePaths) {
        throw 'No developer paths were supplied for the distribution check.'
    }
    $overlap = 2 * (1 + ($privatePaths | ForEach-Object { $_.Length } | Measure-Object -Maximum).Maximum)
    foreach ($file in Get-ChildItem -LiteralPath $Directory -Recurse -File) {
        $stream = [System.IO.File]::OpenRead($file.FullName)
        try {
            $buffer = New-Object byte[] ((1024 * 1024) + $overlap)
            $carried = 0
            while (($read = $stream.Read($buffer, $carried, 1024 * 1024)) -gt 0) {
                $length = $carried + $read
                foreach ($encoding in @([System.Text.Encoding]::ASCII, [System.Text.Encoding]::Unicode)) {
                    $offsets = if ($encoding -eq [System.Text.Encoding]::Unicode) { @(0, 1) } else { @(0) }
                    foreach ($offset in $offsets) {
                        if ($length -le $offset) { continue }
                        $text = $encoding.GetString($buffer, $offset, $length - $offset)
                        foreach ($privatePath in $privatePaths) {
                            if ($text.IndexOf($privatePath, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                                throw "A local developer path was found in the published file '$($file.Name)'."
                            }
                        }
                    }
                }
                $carried = [Math]::Min($length, $overlap)
                [System.Buffer]::BlockCopy($buffer, $length - $carried, $buffer, 0, $carried)
            }
        }
        finally {
            $stream.Dispose()
        }
    }
}

function Get-InnoCompiler {
    $command = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($command) {
        return $command.Source
    }
    $roots = @(
        (Join-Path $env:LOCALAPPDATA 'Programs'),
        ${env:ProgramFiles(x86)},
        $env:ProgramFiles
    ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    foreach ($root in $roots) {
        $candidate = Get-ChildItem -Path $root -Directory -Filter 'Inno Setup*' -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending |
            ForEach-Object { Join-Path $_.FullName 'ISCC.exe' } |
            Where-Object { Test-Path $_ } |
            Select-Object -First 1
        if ($candidate) {
            return $candidate
        }
    }
    throw 'Inno Setup compiler (ISCC.exe) is missing. Install the official JRSoftware Inno Setup package before packaging.'
}

function New-ThirdPartyNotices {
    param(
        [string]$DependencyFile,
        [string]$NuGetRoot,
        [string]$NoticePath
    )
    $dependencyData = Get-Content -LiteralPath $DependencyFile -Raw | ConvertFrom-Json
    $packages = @($dependencyData.libraries.PSObject.Properties |
        Where-Object { $_.Value.type -eq 'package' } |
        Sort-Object Name)
    if ($packages.Count -eq 0) {
        throw 'No runtime NuGet packages were found in the published dependency graph.'
    }

    $rows = New-Object System.Collections.Generic.List[string]
    $licenseTexts = [ordered]@{}
    foreach ($package in $packages) {
        $parts = $package.Name.Split('/')
        if ($parts.Length -ne 2) {
            throw "Unexpected runtime package identity '$($package.Name)'."
        }
        $packageId = $parts[0]
        $packageVersion = $parts[1]
        $packageDirectory = [System.IO.Path]::GetFullPath(
            (Join-Path (Join-Path $NuGetRoot $packageId.ToLowerInvariant()) $packageVersion))
        $nuspecPath = Join-Path $packageDirectory ($packageId + '.nuspec')
        if (-not (Test-Path -LiteralPath $nuspecPath)) {
            throw "NuGet metadata is missing for runtime package '$($package.Name)'."
        }

        $nuspec = New-Object System.Xml.XmlDocument
        $nuspec.Load($nuspecPath)
        $metadata = $nuspec.SelectSingleNode("/*[local-name()='package']/*[local-name()='metadata']")
        $licenseNode = $metadata.SelectSingleNode("*[local-name()='license']")
        $licenseUrlNode = $metadata.SelectSingleNode("*[local-name()='licenseUrl']")
        $authorsNode = $metadata.SelectSingleNode("*[local-name()='authors']")
        $copyrightNode = $metadata.SelectSingleNode("*[local-name()='copyright']")
        if (-not $licenseNode) {
            throw "Runtime package '$($package.Name)' has no declared license metadata."
        }
        $licenseType = $licenseNode.GetAttribute('type')
        $licenseValue = $licenseNode.InnerText.Trim()
        $authors = if ($authorsNode) { $authorsNode.InnerText.Trim() } else { 'Not declared in package metadata' }
        $copyright = if ($copyrightNode) { $copyrightNode.InnerText.Trim() } else { 'Not declared in package metadata' }
        $licenseUrl = if ($licenseUrlNode) { $licenseUrlNode.InnerText.Trim() } else { 'Not declared in package metadata' }
        $rows.Add("$packageId $packageVersion | $licenseValue ($licenseType) | Authors: $authors | $copyright | License URL: $licenseUrl")

        if ($licenseType -eq 'file') {
            $licensePath = [System.IO.Path]::GetFullPath((Join-Path $packageDirectory $licenseValue))
            if (-not $licensePath.StartsWith(
                    $packageDirectory + [System.IO.Path]::DirectorySeparatorChar,
                    [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Package '$($package.Name)' declares a license file outside its package directory."
            }
            if (-not (Test-Path -LiteralPath $licensePath)) {
                throw "License file '$licenseValue' is missing for package '$($package.Name)'."
            }
            $licenseKey = (Get-FileHash -LiteralPath $licensePath -Algorithm SHA256).Hash
            if (-not $licenseTexts.Contains($licenseKey)) {
                $licenseTexts[$licenseKey] = [pscustomobject]@{
                    Name = "$packageId $packageVersion"
                    Text = Get-Content -LiteralPath $licensePath -Raw
                }
            }
            else {
                $licenseTexts[$licenseKey].Name += ", $packageId $packageVersion"
            }
        }
        elseif ($licenseType -eq 'expression') {
            $licensePath = Join-Path $repositoryRoot "distribution\licenses\$licenseValue.txt"
            if (-not (Test-Path -LiteralPath $licensePath)) {
                throw "No bundled license text is configured for '$licenseValue' used by '$($package.Name)'."
            }
            $licenseKey = (Get-FileHash -LiteralPath $licensePath -Algorithm SHA256).Hash
            if (-not $licenseTexts.Contains($licenseKey)) {
                $licenseTexts[$licenseKey] = [pscustomobject]@{
                    Name = $licenseValue
                    Text = Get-Content -LiteralPath $licensePath -Raw
                }
            }
            else {
                $licenseTexts[$licenseKey].Name += ", $packageId $packageVersion"
            }
        }
        else {
            throw "Unsupported NuGet license metadata type '$licenseType' for '$($package.Name)'."
        }
    }
    $interLicensePath = Join-Path $repositoryRoot 'distribution\licenses\Inter-OFL.txt'
    if (-not (Test-Path -LiteralPath $interLicensePath)) {
        throw 'The Inter font OFL license text is missing.'
    }
    $licenseTexts['inter-ofl'] = [pscustomobject]@{
        Name = 'Inter font — SIL Open Font License 1.1'
        Text = Get-Content -LiteralPath $interLicensePath -Raw
    }

    $sections = New-Object System.Collections.Generic.List[string]
    $sections.Add('RELAY THIRD-PARTY RUNTIME NOTICES')
    $sections.Add('')
    $sections.Add('Runtime packages selected from the published win-x64 dependency graph. License expressions, authors, copyright statements, and license URLs are transcribed from each package nuspec.')
    $sections.Add('')
    $sections.Add('RUNTIME PACKAGE ATTRIBUTION')
    $sections.Add(($rows -join [Environment]::NewLine))
    $sections.Add('')
    $sections.Add('LICENSE TEXTS')
    foreach ($license in $licenseTexts.Values) {
        $sections.Add('')
        $sections.Add("===== $($license.Name) =====")
        $sections.Add($license.Text.TrimEnd())
    }
    $sections.Add('')
    $sections.Add('FONT')
    $sections.Add('Avalonia.Fonts.Inter embeds the Inter font. Copyright (c) 2016 The Inter Project Authors. Inter is distributed under the SIL Open Font License 1.1; the complete notice and license text are included in this file.')
    $sections.Add('')
    $sections.Add('INSTALLER TOOL')
    $sections.Add('The installer was generated with Inno Setup by Jordan Russell and Martijn Laan. Inno Setup is not included as a separate program. The compiler displayed "Non-commercial use only". The official commercial-license FAQ says purchase is requested, not strictly required; review the applicable license and intended use before release. https://jrsoftware.org/inno-setup/purchase')
    $sections.Add('')
    $sections.Add('RELAY AND GRAPHIC ASSET RIGHTS')
    $sections.Add('The repository does not establish a product license or rights/attribution for all Relay logos and bundled artwork. This notice does not grant rights to Relay or those assets. Resolve these items before public distribution.')
    Set-Content -LiteralPath $NoticePath -Value ($sections -join [Environment]::NewLine) -Encoding UTF8
}

function Test-AuthenticodeCertificate {
    param([string]$Thumbprint)
    $certificate = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -ErrorAction SilentlyContinue |
        Where-Object { $_.Thumbprint -eq $Thumbprint } |
        Select-Object -First 1
    if (-not $certificate -or -not $certificate.HasPrivateKey -or
        $certificate.NotBefore -gt (Get-Date) -or
        $certificate.NotAfter -le (Get-Date)) {
        throw 'The selected signing certificate is unavailable, expired, not yet valid, or has no private key.'
    }
    $usage = $certificate.Extensions |
        Where-Object { $_ -is [System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] } |
        Select-Object -First 1
    if (-not $usage -or $usage.EnhancedKeyUsages.Value -notcontains '1.3.6.1.5.5.7.3.3') {
        throw 'The selected certificate is not valid for code signing.'
    }
    $chain = New-Object System.Security.Cryptography.X509Certificates.X509Chain
    try {
        if (-not $chain.Build($certificate)) {
            throw 'The selected code-signing certificate does not build a trusted certificate chain.'
        }
    }
    finally {
        $chain.Dispose()
    }
    return $certificate
}

$appVersion = Get-BuildProperty 'Version'
$fileVersion = Get-BuildProperty 'FileVersion'
$assemblyVersion = Get-BuildProperty 'AssemblyVersion'
$informationalVersion = Get-BuildProperty 'InformationalVersion'
if (($appVersion -notmatch '^\d+\.\d+\.\d+$') -or
    ($fileVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') -or
    ($assemblyVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') -or
    ($informationalVersion -ne $appVersion) -or
    ($fileVersion -ne $assemblyVersion)) {
    throw 'Version must use a three-part product version and a four-part file version.'
}
$dotnet = (Get-Command dotnet -ErrorAction Stop).Source
$releaseName = "RELAY-$appVersion-win-x64"
if (-not [string]::IsNullOrWhiteSpace($OutputLabel)) {
    $releaseName += "-$OutputLabel"
}
$releaseDirectory = Join-Path $repositoryRoot "artifacts\distribution\$releaseName"
if (Test-Path -LiteralPath $releaseDirectory) {
    if (-not $ReplaceExisting) {
        throw "Output already exists at '$releaseDirectory'. Move it or rerun with -ReplaceExisting to replace only this generated package directory."
    }
    $expectedRoot = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts\distribution'))
    $resolvedOutput = [System.IO.Path]::GetFullPath($releaseDirectory)
    if (-not $resolvedOutput.StartsWith(
            $expectedRoot + [System.IO.Path]::DirectorySeparatorChar,
            [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing to replace an output directory outside artifacts\distribution.'
    }
}

$distributionRoot = Join-Path $repositoryRoot 'artifacts\distribution'
New-Item -ItemType Directory -Path $distributionRoot -Force | Out-Null
$stagingDirectory = Join-Path $distributionRoot ('.staging-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stagingDirectory | Out-Null
$publishDirectory = Join-Path $stagingDirectory 'app'
$installerPath = Join-Path $stagingDirectory "RELAY-$appVersion-Setup-win-x64.exe"
$signatureStatus = 'Unsigned: no signing certificate was explicitly selected.'
$testFilter = @()
$restoreOptions = @()
if ($SkipRestore) {
    $restoreOptions = @('--no-restore')
}
$testScope = 'The full automated suite ran without a test filter.'
if ($SkipEicarOnSharedHost) {
    $testFilter = @('--filter', (
        'FullyQualifiedName!~Eicar' +
        '&FullyQualifiedName!~RelayShield_RealArchiveScanReturnsRecordedResult'
    ))
    $testScope = 'Tests with Eicar in their name and the conditional real EICAR archive scan were not run on the shared host; isolated EICAR and AMTSO verification remains required.'
}

try {
    Invoke-CheckedCommand -Executable $dotnet -Arguments (@(
        'build', 'Relay.sln', '--configuration', 'Debug', '--verbosity', 'minimal'
    ) + $restoreOptions) -Step 'Debug build'
    Invoke-CheckedCommand -Executable $dotnet -Arguments (@(
        'test', 'Relay.sln', '--configuration', 'Debug', '--no-build', '--verbosity', 'minimal'
    ) + $testFilter) -Step 'Debug tests'
    Invoke-CheckedCommand -Executable $dotnet -Arguments (@(
        'build', 'Relay.sln', '--configuration', 'Release', '--verbosity', 'minimal'
    ) + $restoreOptions) -Step 'Release build'
    Invoke-CheckedCommand -Executable $dotnet -Arguments (@(
        'test', 'Relay.sln', '--configuration', 'Release', '--no-build', '--verbosity', 'minimal'
    ) + $testFilter) -Step 'Release tests'
    $publishProperties = @(
        '--configuration', 'Release',
        '--runtime', 'win-x64',
        '--self-contained', 'true',
        '-p:PublishTrimmed=false',
        '-p:PublishAot=false',
        '-p:UseAppHost=true',
        '-p:DebugType=None',
        '-p:DebugSymbols=false'
    )
    Invoke-CheckedCommand -Executable $dotnet -Arguments (@(
        'build', 'Relay.App\Relay.App.csproj', '--no-incremental'
    ) + $publishProperties + $restoreOptions) -Step 'Clean self-contained win-x64 build'
    Invoke-CheckedCommand -Executable $dotnet -Arguments (@(
        'publish', 'Relay.App\Relay.App.csproj', '--no-build',
        '--output', $publishDirectory
    ) + $publishProperties + $restoreOptions) -Step 'Self-contained win-x64 publish'

    $applicationExecutable = Join-Path $publishDirectory 'Relay.App.exe'
    if (-not (Test-Path -LiteralPath $applicationExecutable)) {
        throw 'The self-contained publish did not produce Relay.App.exe.'
    }
    if (Get-ChildItem -LiteralPath $publishDirectory -Recurse -File -Filter '*.pdb') {
        throw 'Unexpected PDB developer files were included in the publish output.'
    }
    Assert-NoDeveloperPaths -Directory $publishDirectory -Paths @($repositoryRoot, $env:USERPROFILE)
    $nonWindowsNativeFiles = Get-ChildItem -LiteralPath $publishDirectory -Recurse -File |
        Where-Object { $_.Name -match '\.(so|dylib)$' }
    if ($nonWindowsNativeFiles) {
        throw 'The win-x64 publish contains non-Windows native libraries.'
    }
    $nugetRoot = if ($env:NUGET_PACKAGES) {
        $env:NUGET_PACKAGES
    }
    else {
        Join-Path $env:USERPROFILE '.nuget\packages'
    }
    New-ThirdPartyNotices `
        -DependencyFile (Join-Path $publishDirectory 'Relay.App.deps.json') `
        -NuGetRoot $nugetRoot `
        -NoticePath (Join-Path $stagingDirectory 'THIRD-PARTY-NOTICES.txt')

    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'distribution\README.txt') -Destination $stagingDirectory
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'distribution\INSTALL.txt') -Destination $stagingDirectory
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'distribution\KNOWN-LIMITATIONS.txt') -Destination $stagingDirectory
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'distribution\INSTALLER-SMOKE-TESTS.txt') -Destination $stagingDirectory

    $selectedThumbprint = $env:RELAY_SIGN_CERT_THUMBPRINT
    if (-not [string]::IsNullOrWhiteSpace($selectedThumbprint)) {
        $normalizedThumbprint = ($selectedThumbprint -replace '\s', '').ToUpperInvariant()
        if ($normalizedThumbprint -notmatch '^[A-F0-9]{40,64}$') {
            throw 'RELAY_SIGN_CERT_THUMBPRINT must be a SHA-1 or SHA-256 certificate thumbprint.'
        }
        $null = Test-AuthenticodeCertificate $normalizedThumbprint
        $signTool = Get-Command signtool.exe -ErrorAction Stop
        $toSign = @(Get-ChildItem -LiteralPath $publishDirectory -Recurse -File |
            Where-Object { $_.Extension -in @('.exe', '.dll') })
        foreach ($file in $toSign) {
            $null = & $signTool.Source sign /sha1 $normalizedThumbprint /fd SHA256 /tr https://timestamp.digicert.com /td SHA256 $file.FullName 2>&1
            if ($LASTEXITCODE -ne 0) {
                throw "Authenticode signing failed for an application binary (exit code $LASTEXITCODE)."
            }
        }
        $signatureStatus = 'Application binaries and installer signed with a currently valid trusted code-signing certificate.'
    }

    $payloadManifestPath = Join-Path $stagingDirectory 'RELAY-Installer-Payload.txt'
    $payloadHashesPath = Join-Path $stagingDirectory 'RELAY-Installer-Hashes.txt'
    New-InstallerPayloadManifest -PublishDirectory $publishDirectory -ManifestPath $payloadManifestPath `
        -HashesPath $payloadHashesPath -NoticePath (Join-Path $stagingDirectory 'THIRD-PARTY-NOTICES.txt')
    $compiler = Get-InnoCompiler
    Invoke-CheckedCommand -Executable $compiler -Arguments @(
        '/Qp',
        "/DAppVersion=$appVersion",
        "/DAppFileVersion=$fileVersion",
        "/DRepoRoot=$repositoryRoot",
        "/DPublishDir=$publishDirectory",
        "/DPackageDir=$stagingDirectory",
        (Join-Path $repositoryRoot 'installer\RELAY.iss')
    ) -Step 'Inno Setup compilation'
    Remove-Item -LiteralPath $payloadManifestPath -Force -ErrorAction Stop
    Remove-Item -LiteralPath $payloadHashesPath -Force -ErrorAction Stop

    if (-not [string]::IsNullOrWhiteSpace($selectedThumbprint)) {
        $signTool = Get-Command signtool.exe -ErrorAction Stop
        $null = & $signTool.Source sign /sha1 $normalizedThumbprint /fd SHA256 /tr https://timestamp.digicert.com /td SHA256 $installerPath 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "Authenticode signing failed for the installer (exit code $LASTEXITCODE)."
        }
        $null = & $signTool.Source verify /pa $installerPath 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw 'The installer signature did not pass Authenticode verification.'
        }
    }

    $versionInfo = (Get-Item -LiteralPath $applicationExecutable).VersionInfo
    if ($versionInfo.FileVersion -notlike "$fileVersion*") {
        throw "The published EXE file version '$($versionInfo.FileVersion)' does not match '$fileVersion'."
    }
    if ($versionInfo.ProductVersion -notlike "$appVersion*") {
        throw "The published EXE product version '$($versionInfo.ProductVersion)' does not match '$appVersion'."
    }
    $appBytes = (Get-ChildItem -LiteralPath $publishDirectory -Recurse -File |
        Measure-Object -Property Length -Sum).Sum
    $installerBytes = (Get-Item -LiteralPath $installerPath).Length
    $buildReport = @(
        "RELAY $appVersion - local release preparation",
        '',
        "Build configuration: Release",
        'Target: Windows x64, self-contained',
        "Runtime trimming: disabled",
        "Native AOT: disabled",
        "Authenticode: $signatureStatus",
        "Automated test scope: $testScope",
        ('Published application size: {0:N0} bytes' -f $appBytes),
        ('Installer size: {0:N0} bytes' -f $installerBytes),
        '',
        'Historical audit observations below concern earlier builds and do not verify this newly built package.',
        '',
        'The 16.3.0 per-user install/update/uninstall/reinstall, running-app update, shortcut launches and no-dotnet-PATH startup were smoke-tested on the development host; see INSTALLER-SMOKE-TESTS.txt.',
        'A previous 16.4.0 installer (SHA-256 6AC886ED98716F9EC30B8679A8BEA02540094B509A51F9AD4D7932759BB81592) was installed and uninstalled in a disposable path; its shortcut, registration and cleanup were verified. That historical result does not verify this newly built installer. Separately, Debug UI captures covered the empty main window at four resolutions and the Add Game modal at 1920x1080. No game or mod was used.',
        'Three additional Release WALKI runs measured 10,000-mod RefreshAsync at 80.84 ms median (73.66-84.74) with 4,941,080 allocated bytes, compared with the recorded 15.5 median of 49.66 ms and 4,941,152 bytes. The short synthetic comparison is inconclusive; performance certification remains open.',
        'Focused regressions verify temporary file/directory cleanup failures are logged, malformed SMART REPAIR history is reported, mod records are preserved when an existing archive cannot be staged, and stale engine-detection results are not reused when the inventory fingerprint is incomplete or oversized. Large inventories bypass the detection cache for correctness. SHIELD cancellation now logs failed child-process termination.',
        'Final audit follow-up: CONNECT timeouts enter the bounded retry queue. BAG activation holds the per-game operation gate from protection preflight through configuration apply and rollback, while deactivation holds it through restore and state persistence. Configuration apply supports an explicit caller-held gate; regressions verify timeout classification and block competing operations during BAG preflight.',
        'STORAGE preserves unverified existing folder manifests, rejects duplicate folder identities and postpones recovery-copy pruning when required game/mod manifests are missing. Mod deletion restores its staged folder if the recorded archive is outside it. These isolated regression fixtures do not certify every recovery or concurrency case.',
        'WALKI keeps shared active paths Unknown when destination SHA-256 or size cannot be verified against every owner, including locked and externally modified files. Verified identical files remain shared.',
        'SMART RECOMMENDATION reports dependency graph failures, counts resolved required dependents and requires complete current evidence. Proposed disabling is restricted to confirmed conflicts involving the kept mod.',
        'Conflict application blocks stale or incomplete dependency evidence and unselected required dependents, persists disabled states, and attempts reverse-order rollback on failure. An isolated fixture checks actual file withdrawal and SQLite state with a simulated conflict graph; rollback uses a stub. Immediate verification covers conflicts only.',
        'Conflict application rechecks uncached saved mod/graph snapshots, rejects unrelated selections and does not claim verification while uncertain active conflict findings remain.',
        'WALKI previews roll back temporary index and edge changes, read activity in the same transaction and treat projected-activity findings as Unknown. Full staged-content and BAG resource analysis remains incomplete.',
        'WALKI bounds actual reads for indexed GE/UE/UN archive entries and standalone Unity assets and assemblies. Oversized Godot archive resources and Unity standalone assets retain Unknown evidence.',
        'Update preflight additionally compares verified staged and previous Unity loader file mappings against verified mod content, including relevant BAGs. Unsupported or ambiguous layouts remain warnings. The persisted WALKI index still describes the existing version; staged resources and other engines are not completely analyzed, so the release-blocking gap remains.',
        'Staged Unity file comparisons use actual verified registry paths for active mods, with source and destination SHA-256 and size revalidated before decisions and mutation. Missing deployment evidence remains a warning.',
        'Supported staged GE/UE/UN archive resources are also previewed in a rolled-back transaction. Current and BAG matches are Unknown warnings only; resource and deployment coverage remains incomplete.',
        'The update preview inspects Godot PCK entries inside supported archives up to 16 MiB; oversized PCKs and ambiguous duplicate paths remain Unknown. Persistent WALKI indexing is unchanged by the preview.',
        'The update preview inspects nested Unreal PAK indexes up to 32 MiB; matching paths and unreadable containers remain Unknown, and IoStore and payload coverage is incomplete.',
        'The preview heuristically searches bounded UTOC headers for uniquely paired nested IoStore entries up to 32 MiB per entry. Format, payload and full resource verification remain incomplete.',
        'Update preflight also compares the planned dependency graph for newly confirmed declared incompatibilities in current and BAG configurations, excluding uncertain evidence and revalidating snapshots and affected identity content hashes before mutation.',
        'Notification regressions distinguish missing loader, incompatible version, optional or unknown requirements, and missing or unverifiable backups from confirmed integrity mismatches.',
        'Update and dependency notification page actions require available official URLs matching the current source identifiers; mismatches do not expose an open-page action.',
        'Clean-image, separate DPI-scale, live Defender/EICAR/AMTSO, real game/mod, interruption-recovery, legal and signing checks remain incomplete.',
        'A clean Windows image, real game/mod workflows, installer interruption/rollback and low-disk or restricted-permission scenarios were not tested.',
        'Public distribution is blocked pending rights/policy review in KNOWN-LIMITATIONS.txt; see the Authenticode status above for this build.'
    )
    Set-Content -LiteralPath (Join-Path $stagingDirectory 'BUILD-REPORT.txt') -Value $buildReport -Encoding UTF8

    $zipContent = Join-Path $stagingDirectory '.zip-content'
    New-Item -ItemType Directory -Path $zipContent | Out-Null
    Copy-Item -LiteralPath $publishDirectory -Destination (Join-Path $zipContent 'app') -Recurse
    Copy-Item -LiteralPath $installerPath -Destination $zipContent
    foreach ($document in @(
        'README.txt', 'INSTALL.txt', 'KNOWN-LIMITATIONS.txt',
        'INSTALLER-SMOKE-TESTS.txt', 'THIRD-PARTY-NOTICES.txt', 'BUILD-REPORT.txt'
    )) {
        Copy-Item -LiteralPath (Join-Path $stagingDirectory $document) -Destination $zipContent
    }
    $zipPath = Join-Path $stagingDirectory "RELAY-$appVersion-win-x64.zip"
    Compress-Archive -Path (Join-Path $zipContent '*') -DestinationPath $zipPath -CompressionLevel Optimal
    Remove-Item -LiteralPath $zipContent -Recurse

    $textFiles = Get-ChildItem -LiteralPath $stagingDirectory -Recurse -File |
        Where-Object { $_.Extension -in @('.json', '.txt', '.xml', '.config') }
    $secretPattern = '(?i)(api[_-]?key|client[_-]?secret|access[_-]?token)\s*[:=]\s*[A-Za-z0-9._/+~=-]{20,}'
    foreach ($file in $textFiles) {
        $contents = Get-Content -LiteralPath $file.FullName -Raw
        if ($contents.IndexOf($repositoryRoot, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
            throw "A local repository path was found in the package file '$($file.Name)'."
        }
        if ($contents -match $secretPattern) {
            throw "A value matching an API credential pattern was found in the package file '$($file.Name)'."
        }
    }
    $forbiddenFiles = Get-ChildItem -LiteralPath $stagingDirectory -Recurse -File |
        Where-Object {
            ($_.Name -match '^(testhost|Relay\.Tests|.*\.pdb)$') -or
            ($_.Extension -in @('.pak', '.pck', '.ucas', '.utoc', '.7z', '.rar'))
        }
    if ($forbiddenFiles) {
        throw 'A test artifact or user/mod archive was found in the distribution package.'
    }

    if (Test-Path -LiteralPath $releaseDirectory) {
        Remove-Item -LiteralPath $releaseDirectory -Recurse
    }
    New-Item -ItemType Directory -Path $releaseDirectory | Out-Null
    Get-ChildItem -LiteralPath $stagingDirectory -Force |
        Where-Object { $_.Name -ne '.zip-content' } |
        Copy-Item -Destination $releaseDirectory -Recurse

    $checksumFiles = @(
        Get-ChildItem -LiteralPath $releaseDirectory -Recurse -File |
            Where-Object { $_.Name -ne 'SHA256SUMS.txt' }
    )
    $checksums = foreach ($file in $checksumFiles) {
        $relativePath = $file.FullName.Substring($releaseDirectory.Length).TrimStart('\')
        '{0}  {1}' -f (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $relativePath
    }
    Set-Content -LiteralPath (Join-Path $releaseDirectory 'SHA256SUMS.txt') -Value $checksums -Encoding ASCII

    Write-Output "Distribution directory: $releaseDirectory"
    Write-Output "Installer size: $installerBytes bytes"
    Write-Output "Installed application size: $appBytes bytes"
    Write-Output "Signature status: $signatureStatus"
}
finally {
    if (Test-Path -LiteralPath $stagingDirectory) {
        Remove-Item -LiteralPath $stagingDirectory -Recurse
    }
}
