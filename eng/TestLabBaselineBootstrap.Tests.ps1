#requires -Version 5.1
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$modulePath = Join-Path $PSScriptRoot 'TestLabBaselineBootstrap.psm1'
$module = Import-Module -Name $modulePath -Force -PassThru -ErrorAction Stop
try {
    $firstPassword = New-RelayTestLabPassword
    $secondPassword = New-RelayTestLabPassword
    foreach ($password in @($firstPassword, $secondPassword)) {
        if ($password.Length -ne 48 -or $password -notmatch '[A-Z]' -or
            $password -notmatch '[a-z]' -or $password -notmatch '[0-9]' -or
            $password -notmatch '[^A-Za-z0-9]') {
            throw 'Generated bootstrap password failed length or complexity checks.'
        }
    }
    if ($firstPassword -ceq $secondPassword) { throw 'Independent bootstrap passwords unexpectedly matched.' }
    if ((New-RelayTestLabPassword -Length 24).Length -ne 24 -or
        (New-RelayTestLabPassword -Length 128).Length -ne 128) {
        throw 'Bootstrap password generator failed a supported boundary length.'
    }
    Write-Output 'PASS: bootstrap password generation meets independent account complexity requirements.'

    $xmlText = New-RelayTestLabUnattendXml -AdministratorPassword $firstPassword -RunnerPassword $secondPassword
    $xml = [xml]::new()
    $xml.XmlResolver = $null
    $xml.LoadXml($xmlText)
    $namespaces = [Xml.XmlNamespaceManager]::new($xml.NameTable)
    $namespaces.AddNamespace('u', 'urn:schemas-microsoft-com:unattend')
    $namespaces.AddNamespace('wcm', 'http://schemas.microsoft.com/WMIConfig/2002/State')
    $accounts = @($xml.SelectNodes('//u:LocalAccount', $namespaces))
    if ($accounts.Count -ne 2 -or
        $xmlText.Contains($firstPassword) -or $xmlText.Contains($secondPassword) -or
        @($xml.SelectNodes('//u:PlainText[text()="true"]', $namespaces)).Count -gt 0 -or
        @($xml.SelectNodes('//u:LocalAccount/u:Password/u:PlainText[text()="false"]', $namespaces)).Count -ne 2 -or
        @($xml.SelectNodes('//u:AutoLogon/u:Password/u:PlainText[text()="false"]', $namespaces)).Count -ne 1 -or
        $xml.SelectSingleNode('//u:InstallTo/u:DiskID', $namespaces).InnerText -ne '0' -or
        $xml.SelectSingleNode('//u:InstallTo/u:PartitionID', $namespaces).InnerText -ne '3' -or
        $null -ne $xml.SelectSingleNode('//u:UserData/u:ProductKey/u:Key', $namespaces) -or
        $xml.SelectSingleNode('//u:MetaData[u:Key="/IMAGE/INDEX"]/u:Value', $namespaces).InnerText -ne '5' -or
        $xml.SelectSingleNode('//u:ComputerName', $namespaces).InnerText -ne 'RELAY-TEST-LAB') {
        throw 'Generated answer-file shape, target image, account privacy, or disk target is invalid.'
    }
    $names = @($accounts | ForEach-Object { $_.SelectSingleNode('u:Name', $namespaces).InnerText })
    $groups = @($accounts | ForEach-Object { $_.SelectSingleNode('u:Group', $namespaces).InnerText })
    if ($names -notcontains 'RelayLabAdmin' -or $names -notcontains 'RelayTestRunner' -or
        $groups -notcontains 'Administrators' -or $groups -notcontains 'Users') {
        throw 'The answer file does not create exactly the dedicated administrator and standard runner accounts.'
    }
    foreach ($account in $accounts) {
        $encodedPassword = $account.SelectSingleNode('u:Password/u:Value', $namespaces).InnerText
        $decodedPassword = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($encodedPassword))
        if (($account.SelectSingleNode('u:Name', $namespaces).InnerText -eq 'RelayLabAdmin' -and
                $decodedPassword -cne ($firstPassword + 'Password')) -or
            ($account.SelectSingleNode('u:Name', $namespaces).InnerText -eq 'RelayTestRunner' -and
                $decodedPassword -cne ($secondPassword + 'Password'))) {
            throw 'The answer-file password encoding did not round-trip.'
        }
        $decodedPassword = $null
    }
    $autoLogonValue = $xml.SelectSingleNode('//u:AutoLogon/u:Password/u:Value', $namespaces).InnerText
    if ([Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($autoLogonValue)) -cne
        ($firstPassword + 'Password')) {
        throw 'The AutoLogon password does not have the Windows Setup password suffix.'
    }
    Write-Output 'PASS: unattended XML targets only the new disk, selects image index 5, and hides one-time passwords.'

    $testRoot = Join-Path ([IO.Path]::GetTempPath()) ('RelayTestLabBootstrap-' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($testRoot) | Out-Null
    try {
        $directorySecurity = [Security.AccessControl.DirectorySecurity]::new()
        $directorySecurity.SetAccessRuleProtection($true, $false)
        $currentSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
        $systemSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
        $directorySecurity.SetOwner($currentSid)
        foreach ($sid in @($currentSid, $systemSid)) {
            $rule = [Security.AccessControl.FileSystemAccessRule]::new(
                $sid,
                [Security.AccessControl.FileSystemRights]::FullControl,
                [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
                    [Security.AccessControl.InheritanceFlags]::ObjectInherit,
                [Security.AccessControl.PropagationFlags]::None,
                [Security.AccessControl.AccessControlType]::Allow)
            $directorySecurity.AddAccessRule($rule)
        }
        Set-Acl -LiteralPath $testRoot -AclObject $directorySecurity -ErrorAction Stop
        $securePassword = ConvertTo-SecureString -String $firstPassword -AsPlainText -Force
        $credential = [System.Management.Automation.PSCredential]::new('RELAY-TEST-LAB\RelayLabAdmin', $securePassword)
        $credentialPath = Join-Path $testRoot 'session-credentials.bin'
        Protect-RelayTestLabCredential -Credential $credential -Path $credentialPath -Role Session
        $credentialAcl = Get-Acl -LiteralPath $credentialPath -ErrorAction Stop
        $ownerRightsSid = [Security.Principal.SecurityIdentifier]::new('S-1-3-4')
        $ownerRightsDeny = @($credentialAcl.Access | Where-Object {
            $_.AccessControlType -eq [Security.AccessControl.AccessControlType]::Deny -and
            $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -eq $ownerRightsSid.Value -and
            (($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::ChangePermissions) -ne 0) -and
            (($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::TakeOwnership) -ne 0)
        })
        if ($ownerRightsDeny.Count -eq 0) {
            throw 'The DPAPI credential file does not prevent its owner from weakening its ACL.'
        }
        $permissionChangeSucceeded = $false
        try {
            $credentialAcl.RemoveAccessRuleSpecific($ownerRightsDeny[0])
            Set-Acl -LiteralPath $credentialPath -AclObject $credentialAcl -ErrorAction Stop
            $permissionChangeSucceeded = $true
        }
        catch {
            $permissionChangeSucceeded = $false
        }
        $credentialAclAfterAttempt = Get-Acl -LiteralPath $credentialPath -ErrorAction Stop
        if ($permissionChangeSucceeded -or @($credentialAclAfterAttempt.Access | Where-Object {
                $_.AccessControlType -eq [Security.AccessControl.AccessControlType]::Deny -and
                $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -eq $ownerRightsSid.Value
            }).Count -eq 0) {
            throw 'The credential owner was able to remove the Owner Rights ACL protection.'
        }
        $readCredential = Unprotect-RelayTestLabCredential -Path $credentialPath -Role Session
        $pointer = [Runtime.InteropServices.Marshal]::SecureStringToGlobalAllocUnicode($readCredential.Password)
        try {
            $readPassword = [Runtime.InteropServices.Marshal]::PtrToStringUni($pointer)
            if ($readCredential.UserName -cne $credential.UserName -or $readPassword -cne $firstPassword) {
                throw 'DPAPI credential round-trip changed its username or password.'
            }
        }
        finally {
            [Runtime.InteropServices.Marshal]::ZeroFreeGlobalAllocUnicode($pointer)
            $readPassword = $null
        }
        Protect-RelayTestLabCredential -Credential $credential -Path $credentialPath -Role Session -Overwrite
        $readAgain = Unprotect-RelayTestLabCredential -Path $credentialPath -Role Session
        if ($readAgain.UserName -cne $credential.UserName) {
            throw 'Atomic credential replacement did not retain the expected username.'
        }
        $wrongRoleRejected = $false
        try {
            Unprotect-RelayTestLabCredential -Path $credentialPath -Role Runner | Out-Null
        }
        catch { $wrongRoleRejected = $true }
        if (-not $wrongRoleRejected) { throw 'DPAPI credential data was accepted under the wrong role entropy.' }
        $credential.Password.Dispose()
        $readCredential.Password.Dispose()
        $readAgain.Password.Dispose()
        Write-Output 'PASS: DPAPI LocalMachine credential serialization round-trips and atomically replaces safely.'
    }
    finally {
        if (Test-Path -LiteralPath $testRoot -PathType Container) {
            Remove-Item -LiteralPath $testRoot -Recurse -Force -ErrorAction Stop
        }
    }

    $interopTypeName = 'RelayTestLabLsaSecretBootstrapCompileTest'
    $source = (Get-RelayTestLabLsaSecretInteropSource).Replace(
        'RelayTestLabLsaSecret', $interopTypeName)
    Add-Type -TypeDefinition $source -Language CSharp -ErrorAction Stop | Out-Null
    if (-not ($interopTypeName -as [type])) { throw 'LSA secret interop did not compile.' }
    Write-Output 'PASS: Windows LSA secret interop compiles without writing a host credential or registry value.'

    $isoWriterTypeName = 'RelayTestLabIsoWriterBootstrapTest'
    $isoWriterSource = (Get-RelayTestLabIsoWriterSource).Replace(
        'RelayTestLabIsoWriter', $isoWriterTypeName)
    Add-Type -TypeDefinition $isoWriterSource -Language CSharp -ErrorAction Stop | Out-Null
    if (-not ($isoWriterTypeName -as [type])) { throw 'The unattended ISO writer did not compile.' }
    $testRoot = Join-Path ([IO.Path]::GetTempPath()) ('RelayTestLabIso-' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($testRoot) | Out-Null
    try {
        $xmlPath = Join-Path $testRoot 'Autounattend.xml'
        $isoPath = Join-Path $testRoot 'answer.iso'
        [IO.File]::WriteAllText($xmlPath, $xmlText, [Text.UTF8Encoding]::new($false))
        New-RelayTestLabUnattendIso -XmlPath $xmlPath -IsoPath $isoPath | Out-Null
        $isoBytes = [IO.File]::ReadAllBytes($isoPath)
        try {
            $isoSignature = [Text.Encoding]::ASCII.GetString($isoBytes, 32769, 5)
            if ($isoSignature -cne 'CD001' -or $isoBytes.Length -lt 34816) {
                throw 'IMAPI2 did not produce a structurally valid ISO-9660 answer image.'
            }
            $isoText = [Text.Encoding]::UTF8.GetString($isoBytes)
            $encodedAdminPassword = ConvertTo-RelayTestLabUnattendPassword -Password $firstPassword
            $containsUnattendXml = $isoText.Contains($xmlText)
            $containsEncodedPassword = $isoText.Contains($encodedAdminPassword)
            $containsPlainPassword = $isoText.Contains($firstPassword) -or $isoText.Contains($secondPassword)
            if (-not $containsUnattendXml -or -not $containsEncodedPassword -or $containsPlainPassword) {
                throw "Answer ISO content check failed: unattendXml=$containsUnattendXml encodedSecret=$containsEncodedPassword plainSecret=$containsPlainPassword."
            }
        }
        finally {
            [Array]::Clear($isoBytes, 0, $isoBytes.Length)
        }
        Write-Output 'PASS: the built-in IMAPI2 writer creates a valid answer ISO without an external ADK tool.'
    }
    finally {
        if (Test-Path -LiteralPath $testRoot -PathType Container) {
            Remove-Item -LiteralPath $testRoot -Recurse -Force -ErrorAction Stop
        }
    }

    $installerPath = Join-Path $PSScriptRoot 'Install-TestLabBaseline.ps1'
    $tokens = $null
    $parseErrors = $null
    $installerAst = [Management.Automation.Language.Parser]::ParseFile(
        $installerPath, [ref]$tokens, [ref]$parseErrors)
    if ($parseErrors.Count -gt 0) {
        throw ('The Windows PowerShell 5.1 installer has parser errors: ' +
            (($parseErrors | ForEach-Object { $_.Message }) -join '; '))
    }
    if ($installerAst.Extent.Text -notmatch "ValidateSet\('PreflightOnly', 'StageAndInstall', 'Install', 'Resume', 'Rollback'\)" -or
        -not $installerAst.Extent.Text.Contains("if (`$Mode -eq 'StageAndInstall')") -or
        $installerAst.Extent.Text -notmatch 'Stage-TrustedBootstrapBundle' -or
        $installerAst.Extent.Text -notmatch 'Assert-ProtectedBootstrapBundle') {
        throw 'The baseline installer is missing its hash-pinned protected staging entry point.'
    }
    $configurationAclCheck = $installerAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Assert-ProtectedBootstrapConfiguration'
    }, $true)
    if (-not $configurationAclCheck) { throw 'Protected configuration ACL validation is missing.' }
    & ([scriptblock]::Create($configurationAclCheck.Extent.Text + @'
function Assert-RegularPath { param($Path, [switch]$MustExist, [switch]$Directory) }
function Get-Acl { param($LiteralPath, $ErrorAction) return $script:fixtureAcl }
$script:fixtureAcl = [pscustomobject]@{ AreAccessRulesProtected = $true; Access = @() }
$script:fixtureAcl | Add-Member -MemberType ScriptMethod -Name GetOwner -Value {
    param($type) [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
}
$sid = [Security.Principal.SecurityIdentifier]::new('S-1-1-0')
foreach ($rights in @(
    [Security.AccessControl.FileSystemRights]::ReadAndExecute,
    ([Security.AccessControl.FileSystemRights]::ReadAndExecute -bor
        [Security.AccessControl.FileSystemRights]::Synchronize))) {
    $script:fixtureAcl.Access = @([Security.AccessControl.FileSystemAccessRule]::new(
        $sid, $rights, [Security.AccessControl.AccessControlType]::Allow))
    Assert-ProtectedBootstrapConfiguration -Path 'fixture' -Directory
    Assert-ProtectedBootstrapConfiguration -Path 'fixture'
}
foreach ($rights in @(
    [Security.AccessControl.FileSystemRights]::WriteData,
    [Security.AccessControl.FileSystemRights]::AppendData,
    [Security.AccessControl.FileSystemRights]::WriteExtendedAttributes,
    [Security.AccessControl.FileSystemRights]::WriteAttributes,
    [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles,
    [Security.AccessControl.FileSystemRights]::Delete,
    [Security.AccessControl.FileSystemRights]::ChangePermissions,
    [Security.AccessControl.FileSystemRights]::TakeOwnership,
    [Security.AccessControl.FileSystemRights]::Modify,
    [Security.AccessControl.FileSystemRights]::FullControl)) {
    $script:fixtureAcl.Access = @([Security.AccessControl.FileSystemAccessRule]::new(
        $sid, $rights, [Security.AccessControl.AccessControlType]::Allow))
    $rejected = $false
    try { Assert-ProtectedBootstrapConfiguration -Path 'fixture' -Directory }
    catch { $rejected = $_.Exception.Message -match 'grants write access' }
    if (-not $rejected) { throw "Untrusted ACL right '$rights' was not rejected." }
}
'@))
    Write-Output 'PASS: supervisor read access is accepted; untrusted write, delete, and ACL-control rights are rejected.'

    $failureLogger = $installerAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Write-ProtectedBootstrapFailure'
    }, $true)
    if (-not $failureLogger -or $installerAst.Extent.Text -notmatch '(?s)trap\s*\{.*Write-ProtectedBootstrapFailure') {
        throw 'Bootstrap failures are not routed to the protected logger.'
    }
    $logTestRoot = Join-Path ([IO.Path]::GetTempPath()) ('RelayBootstrapLogTest-' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($logTestRoot) | Out-Null
    try {
        & ([scriptblock]::Create("param(`$testRoot)`n" + $failureLogger.Extent.Text + @'
function Assert-ProtectedBootstrapConfiguration { param($Path, [switch]$Directory) }
function Assert-RegularPath { param($Path, [switch]$MustExist, [switch]$Directory) }
function Assert-AdminSystemOnlyAcl { param($Path) }
function New-ProtectedBootstrapDirectory {
    param($Path)
    [IO.Directory]::CreateDirectory($Path) | Out-Null
}
try { throw 'fixture bootstrap failure' }
catch { $failure = $_ }
$path = Write-ProtectedBootstrapFailure -ProtectedRoot $testRoot -Operation 'StageAndInstall' -Failure $failure
$contents = [IO.File]::ReadAllText($path)
if ($contents -notmatch 'Mode: StageAndInstall' -or
    $contents -notmatch 'Message: fixture bootstrap failure' -or
    $contents -notmatch 'ErrorId:' -or $contents -notmatch 'Position:') {
    throw 'The protected bootstrap failure log is missing diagnostic fields.'
}
function Assert-AdminSystemOnlyAcl { param($Path) throw 'unsafe log ACL' }
$rejected = $false
try { Write-ProtectedBootstrapFailure -ProtectedRoot $testRoot -Operation 'Install' -Failure $failure }
catch { $rejected = $_.Exception.Message -eq 'unsafe log ACL' }
if (-not $rejected) { throw 'The failure logger accepted an unsafe log directory.' }
'@)) $logTestRoot
    }
    finally {
        Remove-Item -LiteralPath $logTestRoot -Recurse -Force -ErrorAction Stop
    }
    Write-Output 'PASS: bootstrap failure diagnostics are persisted only after log-directory ACL validation.'
    $currentPrincipal = [Security.Principal.WindowsPrincipal]::new(
        [Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        $installerHash = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToUpperInvariant()
        $elevationRejected = $false
        try {
            & $installerPath -Mode StageAndInstall -RepositoryRoot (Join-Path $PSScriptRoot '..') `
                -ExpectedInstallerSha256 $installerHash
        }
        catch {
            $elevationRejected = $_.Exception.Message -match 'UAC-authorized PowerShell process'
        }
        if (-not $elevationRejected) {
            throw 'Bootstrap staging did not fail closed before protected host or VM operations when not elevated.'
        }
    }
    $initialTransaction = $installerAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Get-InitialTransaction'
    }, $true)
    if (-not $initialTransaction -or
        $initialTransaction.Extent.Text -notmatch "(?m)^\s*AnswerIsoSha256\s*=\s*''\s*$" -or
        $initialTransaction.Extent.Text -notmatch '(?m)^\s*CredentialRotationStarted\s*=\s*\$false\s*$' -or
        $initialTransaction.Extent.Text -notmatch '(?m)^\s*BootstrapLoginAttempts\s*=\s*0\s*$') {
        throw 'A prepared transaction must declare the answer ISO hash and credential-rotation and login-attempt state.'
    }
    $loginCandidates = $installerAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Get-BootstrapLoginCandidates'
    }, $true)
    $completeTransaction = $installerAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Complete-Transaction'
    }, $true)
    if (-not $loginCandidates -or -not $completeTransaction -or
        $completeTransaction.Extent.Text -notmatch
            '(?s)\$Transaction\.CredentialRotationStarted\s*=\s*\$true\s+Write-Transaction\s+-Transaction\s+\$Transaction.*?Invoke-GuestCredentialRotation') {
        throw 'Credential rotation must be journalled before changing either guest account.'
    }
    & ([scriptblock]::Create($loginCandidates.Extent.Text + @'

$password = ConvertTo-SecureString 'fixture-only' -AsPlainText -Force
$temporary = [System.Management.Automation.PSCredential]::new('temporary', $password)
$final = [System.Management.Automation.PSCredential]::new('final', $password)
$transaction = [pscustomobject]@{ CredentialRotationStarted = $false }
$candidates = @(Get-BootstrapLoginCandidates -Transaction $transaction `
    -TemporaryCredential $temporary -FinalCredential $final)
if ($candidates.Count -ne 1 -or $candidates[0].UserName -cne 'temporary') {
    throw 'The unused final credential was attempted before rotation began.'
}
$transaction.CredentialRotationStarted = $true
$candidates = @(Get-BootstrapLoginCandidates -Transaction $transaction `
    -TemporaryCredential $temporary -FinalCredential $final)
if ($candidates.Count -ne 2 -or $candidates[0].UserName -cne 'final' -or
    $candidates[1].UserName -cne 'temporary') {
    throw 'Interrupted credential rotation cannot safely use both possible credentials.'
}
foreach ($invalid in @([pscustomobject]@{}, [pscustomobject]@{ CredentialRotationStarted = 'true' })) {
    $rejected = $false
    try { $null = Get-BootstrapLoginCandidates -Transaction $invalid `
        -TemporaryCredential $temporary -FinalCredential $final }
    catch { $rejected = $true }
    if (-not $rejected) { throw 'An ambiguous credential-rotation state was accepted.' }
}
$password.Dispose()
'@))
    $setupWait = $installerAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Wait-BootstrapSetupSession'
    }, $true)
    $setupSafety = $installerAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Assert-BootstrapSetupVmSafety'
    }, $true)
    if (-not $setupWait -or -not $setupSafety) {
        throw 'The bounded Windows Setup connection or safety function could not be located.'
    }
    & ([scriptblock]::Create($loginCandidates.Extent.Text + "`n" + $setupSafety.Extent.Text + "`n" +
            $setupWait.Extent.Text + @'

$script:recorded = [Collections.Generic.List[int]]::new()
$script:attempted = [Collections.Generic.List[string]]::new()
$script:successAt = 0
$script:setupFault = ''
$script:setupSleeps = 0
function Write-Transaction { param($Transaction) $script:recorded.Add([int]$Transaction.BootstrapLoginAttempts) }
function Get-PinnedVm { param($VmId) return [pscustomobject]@{ State = 'Running' } }
function Get-VMNetworkAdapter {
    [CmdletBinding()] param($VM)
    return [pscustomobject]@{ SwitchName = $(if ($script:setupFault -eq 'network') { 'External' } else { '' }) }
}
function Get-VMFirmware {
    [CmdletBinding()] param($VM)
    return [pscustomobject]@{
        SecureBoot = $(if ($script:setupFault -eq 'secureboot') { 'Off' } else { 'On' })
        SecureBootTemplate = 'MicrosoftWindows'
    }
}
function Get-VMSecurity {
    [CmdletBinding()] param($VM)
    return [pscustomobject]@{ TpmEnabled = ($script:setupFault -ne 'tpm') }
}
function Get-VMKeyProtector { [CmdletBinding()] param($VM) return [byte[]](1, 2) }
function Get-VMHardDiskDrive {
    [CmdletBinding()] param($VM)
    return [pscustomobject]@{ Path = $(if ($script:setupFault -eq 'disk') { 'C:\VM\other.vhdx' } else { 'C:\VM\new.vhdx' }) }
}
function Get-VMDvdDrive {
    [CmdletBinding()] param($VM)
    [pscustomobject]@{ Path = 'C:\VM\windows.iso' }
    [pscustomobject]@{ Path = $(if ($script:setupFault -eq 'media') { 'C:\VM\other.iso' } else { 'C:\VM\answer.iso' }) }
}
function Start-Sleep { param($Seconds) $script:setupSleeps++ }
function New-PSSession {
    [CmdletBinding()] param($VMId, $Credential)
    $script:attempted.Add($Credential.UserName)
    if ($script:recorded.Count -ne $script:attempted.Count) {
        throw 'The login was attempted before its attempt was journalled.'
    }
    if ($script:successAt -eq $script:attempted.Count) {
        return [pscustomobject]@{ State = 'Opened' }
    }
    throw [InvalidOperationException]::new('Guest is not ready.')
}
$password = ConvertTo-SecureString 'fixture-only' -AsPlainText -Force
$temporary = [System.Management.Automation.PSCredential]::new('temporary', $password)
$final = [System.Management.Automation.PSCredential]::new('final', $password)
$transaction = [pscustomobject]@{
    VmId = 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'
    CredentialRotationStarted = $false
    BootstrapLoginAttempts = 0
    NewDiskPath = 'C:\VM\new.vhdx'
    WindowsIsoPath = 'C:\VM\windows.iso'
    AnswerIsoPath = 'C:\VM\answer.iso'
}
$rejected = $false
try {
    $null = Wait-BootstrapSetupSession -Transaction $transaction `
        -TemporaryCredential $temporary -FinalCredential $final -RetryDelaySeconds 0
}
catch { $rejected = $true }
if (-not $rejected -or $transaction.BootstrapLoginAttempts -ne 3 -or
    $script:attempted.Count -ne 3 -or @($script:attempted | Where-Object { $_ -ne 'temporary' }).Count -ne 0 -or
    ($script:recorded -join ',') -cne '1,2,3' -or $script:setupSleeps -ne 2) {
    throw 'Windows Setup did not enforce the journalled three-attempt credential limit.'
}
$rejected = $false
try {
    $null = Wait-BootstrapSetupSession -Transaction $transaction `
        -TemporaryCredential $temporary -FinalCredential $final -RetryDelaySeconds 0
}
catch { $rejected = $true }
if (-not $rejected -or $script:attempted.Count -ne 3) {
    throw 'Restarting setup bypassed the persistent login budget.'
}
foreach ($invalidCount in @(-1, 4, '0')) {
    $transaction.BootstrapLoginAttempts = $invalidCount
    $rejected = $false
    try {
        $null = Wait-BootstrapSetupSession -Transaction $transaction `
            -TemporaryCredential $temporary -FinalCredential $final -RetryDelaySeconds 0
    }
    catch { $rejected = $true }
    if (-not $rejected -or $script:attempted.Count -ne 3) {
        throw 'An invalid persistent login-attempt count was accepted.'
    }
}
$script:recorded.Clear()
$script:attempted.Clear()
$script:setupSleeps = 0
$script:successAt = 2
$transaction.CredentialRotationStarted = $true
$transaction.BootstrapLoginAttempts = 0
$session = Wait-BootstrapSetupSession -Transaction $transaction `
    -TemporaryCredential $temporary -FinalCredential $final -RetryDelaySeconds 0
if ($session.State -ne 'Opened' -or ($script:attempted -join ',') -cne 'final,temporary' -or
    $transaction.BootstrapLoginAttempts -ne 0 -or ($script:recorded -join ',') -cne '1,2,0' -or
    $script:setupSleeps -ne 1) {
    throw 'Interrupted rotation did not retry the possible credentials within the persistent budget.'
}
foreach ($fault in @('network', 'secureboot', 'tpm', 'disk', 'media')) {
    $script:recorded.Clear()
    $script:attempted.Clear()
    $script:setupFault = $fault
    $transaction.BootstrapLoginAttempts = 0
    $rejected = $false
    try {
        $null = Wait-BootstrapSetupSession -Transaction $transaction `
            -TemporaryCredential $temporary -FinalCredential $final -RetryDelaySeconds 0
    }
    catch { $rejected = $true }
    if (-not $rejected -or $transaction.BootstrapLoginAttempts -ne 0 -or
        $script:attempted.Count -ne 0) {
        throw "Windows Setup attempted authentication after the $fault safety condition failed."
    }
}
$password.Dispose()
'@))
    $chainCheck = $installerAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Assert-OriginalDiskChainUnchanged'
    }, $true)
    if (-not $chainCheck) { throw 'The preserved disk chain validator could not be located.' }
    & ([scriptblock]::Create($chainCheck.Extent.Text + @'

$script:currentDisk = [pscustomobject]@{
    Path = 'C:\VM\original.vhdx'; ParentPath = ''; Format = 'VHDX'; SizeBytes = 100
    FileLength = 10; LastWriteUtc = '2026-01-01T00:00:00.0000000Z'; DiskIdentifier = 'disk-id'
}
function Get-ActiveDiskChain { param($Path) return $script:currentDisk }
$savedDisk = $script:currentDisk.PSObject.Copy()
$transaction = [pscustomobject]@{ OriginalDiskChains = @(,@($savedDisk)) }
Assert-OriginalDiskChainUnchanged -Transaction $transaction
foreach ($change in @(
    @{ Property = 'FileLength'; Value = 11 },
    @{ Property = 'LastWriteUtc'; Value = '2026-01-02T00:00:00.0000000Z' }
)) {
    $script:currentDisk = $savedDisk.PSObject.Copy()
    $script:currentDisk.($change.Property) = $change.Value
    $rejected = $false
    try { Assert-OriginalDiskChainUnchanged -Transaction $transaction }
    catch { $rejected = $true }
    if (-not $rejected) { throw "A changed original disk $($change.Property) was accepted." }
}
'@))
    $restoreFunctions = foreach ($functionName in @(
        'Get-FileSha256', 'Assert-RegularPath', 'Restore-CredentialFileFromBackup'
    )) {
        $definition = $installerAst.Find({
            param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
                $node.Name -eq $functionName
        }, $true)
        if (-not $definition) { throw "Required rollback function '$functionName' was not found." }
        $definition.Extent.Text
    }
    $rollbackTestRoot = Join-Path ([IO.Path]::GetTempPath()) ('RelayBootstrapRollback-' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($rollbackTestRoot) | Out-Null
    try {
        $restoreScript = 'param([string]$root)' + "`n" + ($restoreFunctions -join "`n") + @'

$backup = Join-Path $root 'original.bin'
$target = Join-Path $root 'current.bin'
[IO.File]::WriteAllBytes($backup, [byte[]](1, 2, 3, 4))
[IO.File]::WriteAllBytes($target, [byte[]](8, 9))
$hash = Get-FileSha256 -Path $backup
Restore-CredentialFileFromBackup -BackupPath $backup -TargetPath $target -ExpectedSha256 $hash
if ((Get-FileSha256 -Path $target) -cne $hash -or
    (Get-FileSha256 -Path $backup) -cne $hash) {
    throw 'Credential rollback did not preserve and restore the original bytes.'
}
[IO.File]::Delete($target)
Restore-CredentialFileFromBackup -BackupPath $backup -TargetPath $target -ExpectedSha256 $hash
if ((Get-FileSha256 -Path $target) -cne $hash) { throw 'Credential rollback did not restore an absent target.' }
$rejected = $false
try { Restore-CredentialFileFromBackup -BackupPath $backup -TargetPath $target -ExpectedSha256 ('0' * 64) }
catch { $rejected = $true }
if (-not $rejected -or (Get-FileSha256 -Path $target) -cne $hash) {
    throw 'Credential rollback accepted a mismatched backup hash or changed its target.'
}
'@
        & ([scriptblock]::Create($restoreScript)) $rollbackTestRoot
    }
    finally {
        [IO.Directory]::Delete($rollbackTestRoot, $true)
    }
    $connectionFunctions = foreach ($functionName in @(
        'Connect-BaselineGuestSessions', 'Wait-BaselineRunnerLogon'
    )) {
        $definition = $installerAst.Find({
            param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
                $node.Name -eq $functionName
        }, $true)
        if (-not $definition) { throw "Required baseline connection function '$functionName' was not found." }
        $definition.Extent.Text
    }
    & ([scriptblock]::Create(($connectionFunctions -join "`n") + @'

$script:mode = 'transient'
$script:runnerAttempts = 0
$script:sessionAttempts = 0
$script:removed = 0
$script:logonAttempts = 0
$script:vmState = 'Running'
$isolationPath = {
    param($VmId)
    return [pscustomobject]@{ Id = $VmId; State = $script:vmState }
}
function Get-PinnedVm { param($VmId) return [pscustomobject]@{ Id = $VmId } }
function New-PSSession {
    [CmdletBinding()] param($VMId, $Credential)
    if ($Credential.UserName -eq 'admin') {
        $script:sessionAttempts++
        if ($script:mode -eq 'unauthorized') { throw [UnauthorizedAccessException]::new('Access denied.') }
    }
    else {
        $script:runnerAttempts++
        if ($script:mode -eq 'exhausted' -or
            ($script:mode -eq 'transient' -and $script:runnerAttempts -lt 3)) {
            throw [InvalidOperationException]::new('Guest service is not ready.')
        }
    }
    return [pscustomobject]@{ State = 'Opened'; User = $Credential.UserName }
}
function Remove-PSSession {
    [CmdletBinding()] param($Session)
    $script:removed++
}
function Start-Sleep { param($Seconds) }
function Invoke-Command {
    [CmdletBinding()] param($Session, $ScriptBlock)
    $script:logonAttempts++
    if ($script:mode -eq 'desktop' -and $script:logonAttempts -ge 3) {
        return 'RELAY-TEST-LAB\RelayTestRunner'
    }
    return 'RELAY-TEST-LAB\OtherUser'
}
$password = ConvertTo-SecureString 'fixture-only' -AsPlainText -Force
$admin = [System.Management.Automation.PSCredential]::new('admin', $password)
$runner = [System.Management.Automation.PSCredential]::new('runner', $password)
$vmId = [Guid]'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'
$connections = Connect-BaselineGuestSessions -VmId $vmId -SessionCredential $admin `
    -RunnerCredential $runner -RetryDelaySeconds 0
if ($connections.Session.User -ne 'admin' -or $connections.RunnerSession.User -ne 'runner' -or
    $script:sessionAttempts -ne 3 -or $script:runnerAttempts -ne 3 -or $script:removed -ne 2) {
    throw 'Baseline reconnect did not retry bounded transient failures or clean partial sessions.'
}
foreach ($case in @('unauthorized', 'exhausted', 'isolation')) {
    $script:mode = $case
    $script:sessionAttempts = 0
    $script:runnerAttempts = 0
    $script:removed = 0
    $script:vmState = if ($case -eq 'isolation') { 'Off' } else { 'Running' }
    $rejected = $false
    try {
        $null = Connect-BaselineGuestSessions -VmId $vmId -SessionCredential $admin `
            -RunnerCredential $runner -RetryDelaySeconds 0
    }
    catch { $rejected = $true }
    if (-not $rejected -or
        ($case -eq 'unauthorized' -and $script:sessionAttempts -ne 1) -or
        ($case -eq 'exhausted' -and ($script:sessionAttempts -ne 3 -or $script:removed -ne 3)) -or
        ($case -eq 'isolation' -and $script:sessionAttempts -ne 0)) {
        throw "Baseline reconnect did not safely reject $case."
    }
}
$rejected = $false
try {
    $null = Connect-BaselineGuestSessions -VmId $vmId -SessionCredential $admin `
        -RunnerCredential $runner -MaximumAttempts 0
}
catch { $rejected = $true }
if (-not $rejected) { throw 'An invalid reconnect attempt limit was accepted.' }
$script:mode = 'desktop'
$script:logonAttempts = 0
Wait-BaselineRunnerLogon -Session $connections.Session -MaximumAttempts 3 -RetryDelaySeconds 0
if ($script:logonAttempts -ne 3) { throw 'The runner desktop wait did not retry as expected.' }
$script:mode = 'desktop-missing'
$script:logonAttempts = 0
$rejected = $false
try { Wait-BaselineRunnerLogon -Session $connections.Session -MaximumAttempts 2 -RetryDelaySeconds 0 }
catch { $rejected = $true }
if (-not $rejected -or $script:logonAttempts -ne 2) {
    throw 'A missing runner desktop was not rejected after the bounded wait.'
}
$password.Dispose()
'@))
    $manifestCheck = $installerAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'New-CleanBaselineManifest'
    }, $true)
    if (-not $manifestCheck) { throw 'The clean-baseline manifest verifier could not be located.' }
    & ([scriptblock]::Create($manifestCheck.Extent.Text + @'

$expectedIsoSha256 = 'A' * 64
$script:checkpointId = [Guid]'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
$script:checkpointState = 'Off'
$script:checkpointCount = 1
$script:driveCount = 1
$script:diskRoot = 'C:\VM\clean.vhdx'
function Get-PinnedVm { param($VmId) return [pscustomobject]@{ Id = $VmId } }
function Get-VMSnapshot {
    [CmdletBinding()] param($VM)
    for ($index = 0; $index -lt $script:checkpointCount; $index++) {
        [pscustomobject]@{ Id = $script:checkpointId; State = $script:checkpointState }
    }
}
function Get-VMHardDiskDrive {
    [CmdletBinding()] param($VMSnapshot)
    for ($index = 0; $index -lt $script:driveCount; $index++) {
        [pscustomobject]@{ Path = 'C:\VM\checkpoint.avhdx' }
    }
}
function Get-ActiveDiskChain { param($Path) return [pscustomobject]@{ Path = $script:diskRoot } }
$transaction = [pscustomobject]@{
    VmId = 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'
    CleanCheckpointId = 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
    WindowsIsoSha256 = $expectedIsoSha256
    NewDiskPath = 'C:\VM\clean.vhdx'
    StartedUtc = '2026-01-01T00:00:00Z'
    BaselineVerification = [pscustomobject]@{
        VmId = 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'
        NewDiskPath = 'C:\VM\clean.vhdx'
        CleanInstallationVerified = $true
        CheckpointRestored = $true
        IsolationVerified = $true
    }
}
$manifest = New-CleanBaselineManifest -Transaction $transaction
if ($manifest.CheckpointId -cne $transaction.CleanCheckpointId -or
    $manifest.WindowsIsoSha256 -cne $expectedIsoSha256 -or
    $manifest.BootstrapStartedUtc -cne $transaction.StartedUtc) {
    throw 'The baseline manifest did not bind the checkpoint, approved image and transaction.'
}
foreach ($case in @('unrestored', 'unclean', 'isolation', 'vm', 'checkpoint', 'duplicate',
        'disk', 'missingdisk', 'multipledisks', 'state', 'iso')) {
    $script:checkpointId = [Guid]'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
    $script:checkpointState = 'Off'
    $script:checkpointCount = 1
    $script:driveCount = 1
    $script:diskRoot = 'C:\VM\clean.vhdx'
    $transaction.BaselineVerification.CheckpointRestored = $true
    $transaction.BaselineVerification.CleanInstallationVerified = $true
    $transaction.BaselineVerification.IsolationVerified = $true
    $transaction.BaselineVerification.VmId = $transaction.VmId
    $transaction.WindowsIsoSha256 = $expectedIsoSha256
    switch ($case) {
        'unrestored' { $transaction.BaselineVerification.CheckpointRestored = $false }
        'unclean' { $transaction.BaselineVerification.CleanInstallationVerified = $false }
        'isolation' { $transaction.BaselineVerification.IsolationVerified = $false }
        'vm' { $transaction.BaselineVerification.VmId = 'cccccccc-cccc-cccc-cccc-cccccccccccc' }
        'checkpoint' { $script:checkpointId = [Guid]'cccccccc-cccc-cccc-cccc-cccccccccccc' }
        'duplicate' { $script:checkpointCount = 2 }
        'disk' { $script:diskRoot = 'C:\VM\other.vhdx' }
        'missingdisk' { $script:driveCount = 0 }
        'multipledisks' { $script:driveCount = 2 }
        'state' { $script:checkpointState = 'Saved' }
        'iso' { $transaction.WindowsIsoSha256 = 'B' * 64 }
    }
    $rejected = $false
    try { $null = New-CleanBaselineManifest -Transaction $transaction }
    catch { $rejected = $true }
    if (-not $rejected) { throw "The baseline manifest accepted invalid $case evidence." }
}
'@))
    $pathCheck = $installerAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Assert-RegularPath'
    }, $true)
    if (-not $pathCheck) { throw 'The installer path validator could not be located.' }
    & ([scriptblock]::Create($pathCheck.Extent.Text + @'

function Test-Path { return $true }
function Get-Item {
    return [pscustomobject]@{
        Attributes = [IO.FileAttributes]::Normal
        PSIsContainer = $false
        Length = 23GB
    }
}
$rejected = $false
try { Assert-RegularPath -Path 'C:\test.vhdx' -MustExist }
catch { $rejected = $true }
if (-not $rejected) { throw 'An oversized ordinary file unexpectedly passed validation.' }
Assert-RegularPath -Path 'C:\test.vhdx' -MustExist -MaximumFileBytes ([long]::MaxValue)
'@))
    $checkpointCheck = $installerAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Create-And-RestoreCleanCheckpoint'
    }, $true)
    if (-not $checkpointCheck) { throw 'The clean checkpoint handler could not be located.' }
    & ([scriptblock]::Create($checkpointCheck.Extent.Text + @'

$script:events = [Collections.Generic.List[string]]::new()
$script:snapshotCreated = $false
$expectedCheckpointName = 'RELAY LAB READY'
function Stop-GuestVmSafely { param($VmId) $script:events.Add('stop') }
function Rename-PreviousReadyCheckpoint { param($Transaction) $script:events.Add('rename') }
function Get-PinnedVm { param($VmId) return [pscustomobject]@{ State = 'Off' } }
function Get-VMSnapshot {
    param($VM)
    if ($script:snapshotCreated) {
        return [pscustomobject]@{
            Id = 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
            Name = 'RELAY LAB READY'
            State = 'Off'
        }
    }
}
function Checkpoint-VM {
    param($VM, $SnapshotName)
    if ($SnapshotName -cne 'RELAY LAB READY' -or
        $script:events.Count -eq 0 -or $script:events[0] -cne 'stop') {
        throw 'Checkpoint was not named and created after an offline shutdown.'
    }
    $script:events.Add('checkpoint')
    $script:snapshotCreated = $true
}
function Restore-VMSnapshot { param($VMSnapshot, $Confirm) $script:events.Add('restore') }
function Write-Transaction { param($Transaction) }
function Start-VM { param($VM) $script:events.Add('start') }
function Wait-ForVmState { param($VmId, $State, $TimeoutSeconds) }
$transaction = [pscustomobject]@{
    VmId = 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'
    OriginalSnapshotIds = @()
    CleanCheckpointId = ''
    Stage = 'FreshDiskBooted'
}
Create-And-RestoreCleanCheckpoint -Transaction $transaction
if (($script:events -join ',') -cne 'stop,rename,checkpoint,restore,start' -or
    $transaction.Stage -cne 'CheckpointRestored') {
    throw 'Offline checkpoint creation and restoration did not follow the expected transaction order.'
}
'@))
    $imageCheck = $installerAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Get-ApprovedWindowsImage'
    }, $true)
    if (-not $imageCheck) { throw 'The Windows ISO image validator could not be located.' }
    & ([scriptblock]::Create($imageCheck.Extent.Text + @'

$script:preexisting = $false
$script:failInspection = $false
$script:mountCount = 0
$script:dismountCount = 0
function Get-DiskImage { param($ImagePath) return [pscustomobject]@{ Attached = $script:preexisting } }
function Mount-DiskImage {
    param($ImagePath, $Access, $PassThru)
    if ($Access -cne 'ReadOnly') { throw 'The Windows ISO must be mounted read-only.' }
    $script:mountCount++
    return [pscustomobject]@{ Attached = $true }
}
function Get-Volume {
    param([Parameter(ValueFromPipeline = $true)]$InputObject)
    process { return [pscustomobject]@{ DriveLetter = 'C' } }
}
function Test-Path { param($LiteralPath, $PathType) return $LiteralPath.EndsWith('install.esd') }
function Get-WindowsImage {
    param($ImagePath, $Index)
    if ($script:failInspection) { throw 'Inspection failed.' }
    if ($ImagePath -cne 'C:\sources\install.esd' -or $Index -ne 5) {
        throw 'DISM received an unexpected install image or index.'
    }
    return [pscustomobject]@{ EditionId = 'Professional' }
}
function Dismount-DiskImage { param($ImagePath) $script:dismountCount++ }
$result = Get-ApprovedWindowsImage -Path 'C:\approved.iso'
if ($result.EditionId -cne 'Professional' -or $script:mountCount -ne 1 -or $script:dismountCount -ne 1) {
    throw 'Windows ISO inspection did not inspect and release its own mount.'
}
$script:failInspection = $true
try { Get-ApprovedWindowsImage -Path 'C:\approved.iso'; throw 'Inspection unexpectedly succeeded.' }
catch { if ($_.Exception.Message -cne 'Inspection failed.') { throw } }
if ($script:dismountCount -ne 2) { throw 'Failed image inspection did not release its own mount.' }
$script:preexisting = $true
try { Get-ApprovedWindowsImage -Path 'C:\approved.iso'; throw 'Existing mount unexpectedly accepted.' }
catch { if ($_.Exception.Message -notmatch 'already mounted') { throw } }
if ($script:mountCount -ne 2 -or $script:dismountCount -ne 2) {
    throw 'The validator modified a pre-existing Windows ISO mount.'
}
'@))
    $installerText = [IO.File]::ReadAllText($installerPath)
    $helperPinMatch = [regex]::Match($installerText, '\$expectedHelperSha256\s*=\s*''([0-9A-Fa-f]{64})''')
    if (-not $helperPinMatch.Success -or
        $helperPinMatch.Groups[1].Value.ToUpperInvariant() -cne
            (Get-FileHash -LiteralPath $modulePath -Algorithm SHA256).Hash.ToUpperInvariant()) {
        throw 'The installer helper module pin does not match the tested module contents.'
    }
    $supervisorText = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'TestLabBridgeStart.ps1'))
    foreach ($name in @('session', 'runner')) {
        $assignment = '$' + $name + "CredentialPath = Join-Path `$protectedRoot '$name-credentials.bin'"
        if (-not $installerText.Contains($assignment) -or -not $supervisorText.Contains($assignment)) {
            throw "Bootstrap and supervisor disagree on the $name credential path."
        }
    }
    if ($installerText -match '(?im)^\s*(New-VM|Set-VMNetworkAdapter|Enable-VMTPM|Disable-VMTPM)\b' -or
        $installerText -match '(?i)ExecutionPolicy\s+Bypass|Start-Process.{0,100}-Verb\s+RunAs') {
        throw 'The baseline installer contains a prohibited VM creation, network/security change, or UAC bypass pattern.'
    }
    if ($installerText -notmatch 'Assert-Elevated' -or
        $installerText -notmatch 'Restore-OriginalVmConfiguration' -or
        $installerText -notmatch 'CheckpointRestored' -or
        $installerText -notmatch 'Assert-AdminSystemOnlyAcl' -or
        $installerText -notmatch 'Assert-OwnerRightsAclProtection' -or
        $installerText -notmatch 'Protect-TransactionFile' -or
        $installerText -notmatch 'GetOwner\(\[Security\.Principal\.SecurityIdentifier\]\)' -or
        $installerText -notmatch 'InteractiveUser -notmatch' -or
        $installerText -notmatch 'AutoLogonEnabled' -or
        $installerText -match '(?s)Remove-ItemProperty.{0,200}SilentlyContinue' -or
        $installerText -notmatch 'plaintext Winlogon DefaultPassword registry value could not be removed' -or
        $installerText -notmatch '100GB' -or
        $installerText -match 'expectedHelperSha256\s*=\s*[''"]PENDING[''"]') {
        throw 'The installer is missing a required safety, rollback, elevation, or clean-baseline verification gate.'
    }
    Write-Output 'PASS: installer parses under Windows PowerShell 5.1 and preserves the VM, network, Secure Boot, and UAC gates.'
}
finally {
    if ($module) { Remove-Module -ModuleInfo $module -Force -ErrorAction SilentlyContinue }
}
