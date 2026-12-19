#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter()]
    [string]$RepositoryRoot = (Join-Path $PSScriptRoot '..'),
    [Parameter()]
    [switch]$ConfirmNoHostDriveRedirection,
    [Parameter()]
    [switch]$ConfirmOnlyDisposableGuestDisks,
    [Parameter()]
    [switch]$GrantExistingTaskRunAccess,
    [Parameter()]
    [switch]$RepairStagingAccess
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($PSVersionTable.PSVersion.Major -ne 5 -or -not [Environment]::Is64BitProcess) {
    throw 'Run this installer using 64-bit Windows PowerShell 5.1.'
}
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'The one-time installer must run in an authorized elevated PowerShell process.'
}
if ($GrantExistingTaskRunAccess -and $RepairStagingAccess) {
    throw 'Choose only one existing-installation repair operation.'
}
if (-not ($GrantExistingTaskRunAccess -or $RepairStagingAccess) -and
    (-not $ConfirmNoHostDriveRedirection -or -not $ConfirmOnlyDisposableGuestDisks)) {
    throw 'Confirm that no host drives are redirected and the VM uses only disposable guest disks.'
}

$approvedHashes = [ordered]@{
    Manager = '9F2A833D9CF3B3913D5D35A42ECF127F46DE8C7CC3B7C41EA28F07A6E6EC4105'
    Bridge  = '578D2256B2DACE001A1A5F8ED041DB24C12D1B7391EB11D22F0471D4AD920C92'
    TestLab = '8FBF7D1628DCACFE68B9A683396042285EEF965D854343808BD53841AED6A3A4'
    Start   = 'DF4888F83CE3F94D73F835D309816EC3EE567328D8EB379F80DF014B3249E36E'
    Isolation = 'E3004DCF969D3B0E4DB7BC96851995966BD41CCD69FF60CFFBE457D18AA8F255'
}
$previousApprovedStartHash = '0DD5813B78623B1A820CF399226E6CBFFC184A2CD8BDAAF454610BD875FE2192'
if (@($approvedHashes.Values | Where-Object { $_ -notmatch '^[0-9A-F]{64}$' }).Count -ne 0) {
    throw 'Installer script hash pins are incomplete; do not install.'
}
if ($previousApprovedStartHash -notmatch '^[0-9A-F]{64}$') {
    throw 'The previous supervisor-start hash pin is invalid; do not repair.'
}

function Get-FileSha256 {
    param([string]$Path)
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256 -ErrorAction Stop).Hash.ToUpperInvariant()
}

function Update-ProtectedSupervisorStart {
    param(
        [string]$SourcePath,
        [string]$ProtectedRoot,
        [object]$Config,
        [string]$PreviousHash,
        [string]$ExpectedHash
    )
    $scriptPath = Join-Path $ProtectedRoot 'eng\TestLabBridgeStart.ps1'
    $configPath = Join-Path $ProtectedRoot 'config.json'
    foreach ($path in @($scriptPath, $configPath, $SourcePath)) {
        $item = Get-Item -LiteralPath $path -Force -ErrorAction Stop
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Refusing to update a reparse-point supervisor file: '$path'."
        }
    }

    $currentConfigHash = [string]$Config.ExpectedHashes.Start
    $currentScriptHash = Get-FileSha256 -Path $scriptPath
    $sourceHash = Get-FileSha256 -Path $SourcePath
    $previousScriptState = $currentConfigHash -ceq $PreviousHash -and
        $currentScriptHash -ceq $PreviousHash
    $interruptedScriptState = $currentConfigHash -ceq $PreviousHash -and
        $currentScriptHash -ceq $ExpectedHash
    $currentScriptState = $currentConfigHash -ceq $ExpectedHash -and
        $currentScriptHash -ceq $ExpectedHash
    if ($sourceHash -cne $ExpectedHash -or
        (-not $previousScriptState -and -not $interruptedScriptState -and -not $currentScriptState)) {
        throw 'The protected supervisor script/configuration does not match an approved old, current, or retryable update state.'
    }
    if ($currentScriptState) { return $false }

    $suffix = [Guid]::NewGuid().ToString('N')
    $stagedScriptPath = Join-Path (Split-Path -Parent $scriptPath) ('.TestLabBridgeStart.' + $suffix + '.tmp')
    $stagedConfigPath = Join-Path $ProtectedRoot ('.config.' + $suffix + '.tmp')
    $scriptBackupPath = Join-Path (Split-Path -Parent $scriptPath) ('.TestLabBridgeStart.' + $suffix + '.bak')
    $configBackupPath = Join-Path $ProtectedRoot ('.config.' + $suffix + '.bak')
    try {
        if ($previousScriptState) {
            [IO.File]::Copy($SourcePath, $stagedScriptPath, $false)
            if ((Get-FileSha256 -Path $stagedScriptPath) -cne $ExpectedHash) {
                throw 'The staged supervisor-start script did not match its approved SHA-256.'
            }
            $originalAttributes = [IO.File]::GetAttributes($scriptPath)
            $writableAttributes = [IO.FileAttributes]([int]$originalAttributes -band
                (-bnot [int][IO.FileAttributes]::ReadOnly))
            if ($writableAttributes -ne $originalAttributes) {
                [IO.File]::SetAttributes($scriptPath, $writableAttributes)
            }
            try {
                [IO.File]::Replace($stagedScriptPath, $scriptPath, $scriptBackupPath)
            }
            catch {
                if (Test-Path -LiteralPath $scriptPath -PathType Leaf) {
                    [IO.File]::SetAttributes($scriptPath, $originalAttributes)
                }
                throw
            }
            [IO.File]::SetAttributes($scriptPath, [IO.FileAttributes]::ReadOnly)
            if ((Get-FileSha256 -Path $scriptPath) -cne $ExpectedHash) {
                throw 'The protected supervisor-start script failed post-replacement SHA-256 verification.'
            }
        }

        $Config.ExpectedHashes.Start = $ExpectedHash
        [IO.File]::WriteAllText($stagedConfigPath, ($Config | ConvertTo-Json -Depth 4),
            [Text.UTF8Encoding]::new($false))
        $stagedConfig = Get-Content -LiteralPath $stagedConfigPath -Raw -ErrorAction Stop |
            ConvertFrom-Json -ErrorAction Stop
        if ($stagedConfig.ExpectedHashes.Start -cne $ExpectedHash) {
            throw 'The staged supervisor configuration did not retain its approved start-script hash.'
        }
        [IO.File]::Replace($stagedConfigPath, $configPath, $configBackupPath)
        $persistedConfig = Get-Content -LiteralPath $configPath -Raw -ErrorAction Stop |
            ConvertFrom-Json -ErrorAction Stop
        if ($persistedConfig.ExpectedHashes.Start -cne $ExpectedHash -or
            (Get-FileSha256 -Path $scriptPath) -cne $ExpectedHash) {
            throw 'The protected supervisor script/configuration update failed post-replacement verification.'
        }
        return $true
    }
    finally {
        foreach ($stagedPath in @($stagedScriptPath, $stagedConfigPath, $scriptBackupPath, $configBackupPath)) {
            if (Test-Path -LiteralPath $stagedPath -PathType Leaf) {
                [IO.File]::SetAttributes($stagedPath, [IO.FileAttributes]::Normal)
                [IO.File]::Delete($stagedPath)
            }
        }
    }
}

function Get-LocalUserIfPresent {
    param([string]$Name)
    try {
        return (Get-LocalUser -Name $Name -ErrorAction Stop)
    }
    catch {
        if ($_.FullyQualifiedErrorId -eq 'UserNotFound,Microsoft.PowerShell.Commands.GetLocalUserCommand') {
            return $null
        }
        throw
    }
}

function Get-ScheduledTaskIfPresent {
    param([string]$Name)
    try {
        return (Get-ScheduledTask -TaskName $Name -ErrorAction Stop)
    }
    catch {
        if ($_.FullyQualifiedErrorId -eq 'CmdletizationQuery_NotFound_TaskName,Get-ScheduledTask') {
            return $null
        }
        throw
    }
}

function Initialize-AccountRightsApi {
    if ('RelayTestLabAccountRights' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

public static class RelayTestLabAccountRights
{
    private const uint PolicyCreateAccount = 0x0010;
    private const uint PolicyLookupNames = 0x0800;
    private const uint StatusSuccess = 0;
    private const uint StatusObjectNameNotFound = 0xC0000034;
    private const string BatchLogonRight = "SeBatchLogonRight";

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaObjectAttributes
    {
        public uint Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaUnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [DllImport("advapi32.dll", PreserveSig = true)]
    private static extern uint LsaOpenPolicy(
        IntPtr systemName,
        ref LsaObjectAttributes objectAttributes,
        uint desiredAccess,
        out IntPtr policyHandle);

    [DllImport("advapi32.dll", PreserveSig = true)]
    private static extern uint LsaEnumerateAccountRights(
        IntPtr policyHandle,
        IntPtr accountSid,
        out IntPtr userRights,
        out uint countOfRights);

    [DllImport("advapi32.dll", PreserveSig = true)]
    private static extern uint LsaAddAccountRights(
        IntPtr policyHandle,
        IntPtr accountSid,
        [In] LsaUnicodeString[] userRights,
        uint countOfRights);

    [DllImport("advapi32.dll", PreserveSig = true)]
    private static extern uint LsaRemoveAccountRights(
        IntPtr policyHandle,
        IntPtr accountSid,
        [MarshalAs(UnmanagedType.U1)] bool allRights,
        [In] LsaUnicodeString[] userRights,
        uint countOfRights);

    [DllImport("advapi32.dll", PreserveSig = true)]
    private static extern uint LsaFreeMemory(IntPtr buffer);

    [DllImport("advapi32.dll", PreserveSig = true)]
    private static extern uint LsaClose(IntPtr policyHandle);

    [DllImport("advapi32.dll", PreserveSig = true)]
    private static extern uint LsaNtStatusToWinError(uint status);

    public static bool AddBatchLogonRightIfMissing(string sidValue)
    {
        IntPtr sidBuffer = AllocateSid(sidValue);
        IntPtr policyHandle = IntPtr.Zero;
        try
        {
            policyHandle = OpenPolicy(PolicyCreateAccount | PolicyLookupNames);
            if (HasBatchLogonRight(policyHandle, sidBuffer))
            {
                return false;
            }

            ApplyBatchLogonRight(policyHandle, sidBuffer, true);
            try
            {
                if (!HasBatchLogonRight(policyHandle, sidBuffer))
                {
                    throw new InvalidOperationException("Windows did not retain the supervisor batch-logon right.");
                }
            }
            catch
            {
                ApplyBatchLogonRight(policyHandle, sidBuffer, false);
                throw;
            }
            return true;
        }
        finally
        {
            if (policyHandle != IntPtr.Zero) LsaClose(policyHandle);
            Marshal.FreeHGlobal(sidBuffer);
        }
    }

    public static void RemoveBatchLogonRight(string sidValue)
    {
        IntPtr sidBuffer = AllocateSid(sidValue);
        IntPtr policyHandle = IntPtr.Zero;
        try
        {
            policyHandle = OpenPolicy(PolicyCreateAccount | PolicyLookupNames);
            if (!HasBatchLogonRight(policyHandle, sidBuffer))
            {
                return;
            }

            ApplyBatchLogonRight(policyHandle, sidBuffer, false);
            if (HasBatchLogonRight(policyHandle, sidBuffer))
            {
                throw new InvalidOperationException("Windows did not remove the supervisor batch-logon right.");
            }
        }
        finally
        {
            if (policyHandle != IntPtr.Zero) LsaClose(policyHandle);
            Marshal.FreeHGlobal(sidBuffer);
        }
    }

    private static IntPtr AllocateSid(string sidValue)
    {
        var sid = new SecurityIdentifier(sidValue);
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        IntPtr buffer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, buffer, bytes.Length);
        Array.Clear(bytes, 0, bytes.Length);
        return buffer;
    }

    private static IntPtr OpenPolicy(uint desiredAccess)
    {
        var attributes = new LsaObjectAttributes();
        attributes.Length = (uint)Marshal.SizeOf(typeof(LsaObjectAttributes));
        IntPtr policyHandle;
        ThrowOnFailure(LsaOpenPolicy(IntPtr.Zero, ref attributes, desiredAccess, out policyHandle),
            "LsaOpenPolicy");
        return policyHandle;
    }

    private static bool HasBatchLogonRight(IntPtr policyHandle, IntPtr sidBuffer)
    {
        IntPtr rightsBuffer = IntPtr.Zero;
        uint rightsCount;
        uint status = LsaEnumerateAccountRights(policyHandle, sidBuffer, out rightsBuffer, out rightsCount);
        if (status == StatusObjectNameNotFound)
        {
            return false;
        }
        ThrowOnFailure(status, "LsaEnumerateAccountRights");
        try
        {
            int entrySize = Marshal.SizeOf(typeof(LsaUnicodeString));
            for (uint index = 0; index < rightsCount; index++)
            {
                IntPtr entryPointer = IntPtr.Add(rightsBuffer, checked((int)index * entrySize));
                var entry = (LsaUnicodeString)Marshal.PtrToStructure(entryPointer, typeof(LsaUnicodeString));
                string right = Marshal.PtrToStringUni(entry.Buffer, entry.Length / 2);
                if (String.Equals(right, BatchLogonRight, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
        finally
        {
            if (rightsBuffer != IntPtr.Zero) LsaFreeMemory(rightsBuffer);
        }
    }

    private static void ApplyBatchLogonRight(IntPtr policyHandle, IntPtr sidBuffer, bool add)
    {
        IntPtr rightBuffer = Marshal.StringToHGlobalUni(BatchLogonRight);
        try
        {
            var right = new LsaUnicodeString();
            right.Length = (ushort)(BatchLogonRight.Length * 2);
            right.MaximumLength = (ushort)(right.Length + 2);
            right.Buffer = rightBuffer;
            uint status = add
                ? LsaAddAccountRights(policyHandle, sidBuffer, new[] { right }, 1)
                : LsaRemoveAccountRights(policyHandle, sidBuffer, false, new[] { right }, 1);
            ThrowOnFailure(status, add ? "LsaAddAccountRights" : "LsaRemoveAccountRights");
        }
        finally
        {
            Marshal.FreeHGlobal(rightBuffer);
        }
    }

    private static void ThrowOnFailure(uint status, string operation)
    {
        if (status == StatusSuccess) return;
        uint error = LsaNtStatusToWinError(status);
        throw new Win32Exception((int)error, operation + " failed.");
    }
}
'@ -Language CSharp -ErrorAction Stop | Out-Null
}

function Add-SupervisorBatchLogonRight {
    param([Security.Principal.SecurityIdentifier]$Sid)
    Initialize-AccountRightsApi
    [RelayTestLabAccountRights]::AddBatchLogonRightIfMissing($Sid.Value)
}

function Remove-SupervisorBatchLogonRight {
    param([Security.Principal.SecurityIdentifier]$Sid)
    Initialize-AccountRightsApi
    [RelayTestLabAccountRights]::RemoveBatchLogonRight($Sid.Value)
}

function New-TaskClientRunSecurityDescriptor {
    param([Security.Principal.SecurityIdentifier]$ClientSid)
    'O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;' + $ClientSid.Value + ')'
}

function Test-TaskClientRunSecurityDescriptor {
    param(
        [string]$SecurityDescriptor,
        [Security.Principal.SecurityIdentifier]$ClientSid
    )
    $descriptor = [Security.AccessControl.RawSecurityDescriptor]::new($SecurityDescriptor)
    if ($descriptor.Owner.Value -ne 'S-1-5-32-544' -or
        $descriptor.Group.Value -ne 'S-1-5-18' -or
        ($descriptor.ControlFlags -band [Security.AccessControl.ControlFlags]::DiscretionaryAclProtected) -eq 0 -or
        $descriptor.DiscretionaryAcl.Count -ne 3) {
        return $false
    }

    $expectedAccess = @(
        [pscustomobject]@{
            Sid = 'S-1-5-18'
            Mask = [int][Security.AccessControl.FileSystemRights]::FullControl
            EquivalentMask = [int][Security.AccessControl.FileSystemRights]::FullControl
        },
        [pscustomobject]@{
            Sid = 'S-1-5-32-544'
            Mask = [int][Security.AccessControl.FileSystemRights]::FullControl
            EquivalentMask = [int][Security.AccessControl.FileSystemRights]::FullControl
        },
        [pscustomobject]@{
            Sid = $ClientSid.Value
            Mask = [int]-1610612736
            EquivalentMask = [int](
                [Security.AccessControl.FileSystemRights]::ReadAndExecute -bor
                [Security.AccessControl.FileSystemRights]::Synchronize)
        }
    )
    foreach ($entry in $expectedAccess) {
        $matchingAces = @($descriptor.DiscretionaryAcl | Where-Object {
            $_ -is [Security.AccessControl.QualifiedAce] -and
            $_.AceQualifier -eq [Security.AccessControl.AceQualifier]::AccessAllowed -and
            $_.SecurityIdentifier.Value -eq $entry.Sid
        })
        if ($matchingAces.Count -ne 1 -or
            ($matchingAces[0].AccessMask -ne $entry.Mask -and
                $matchingAces[0].AccessMask -ne $entry.EquivalentMask) -or
            $matchingAces[0].AceFlags -ne [Security.AccessControl.AceFlags]::None) {
            return $false
        }
    }
    return $true
}

function Set-TaskClientRunAccess {
    param(
        [string]$TaskName,
        [Security.Principal.SecurityIdentifier]$ClientSid
    )
    $service = $null
    $folder = $null
    $task = $null
    try {
        $service = New-Object -ComObject 'Schedule.Service' -ErrorAction Stop
        $service.Connect()
        $folder = $service.GetFolder('\')
        $task = $folder.GetTask($TaskName)
        $updatedDescriptor = New-TaskClientRunSecurityDescriptor -ClientSid $ClientSid
        $securityDescriptor = $task.GetSecurityDescriptor(0x7)
        if (-not (Test-TaskClientRunSecurityDescriptor -SecurityDescriptor $securityDescriptor -ClientSid $ClientSid)) {
            $task.SetSecurityDescriptor($updatedDescriptor, 0x10)
        }
        $verifiedDescriptor = $task.GetSecurityDescriptor(0x7)
        if (-not (Test-TaskClientRunSecurityDescriptor -SecurityDescriptor $verifiedDescriptor -ClientSid $ClientSid)) {
            throw 'The supervisor task did not retain its exact protected read/run ACL.'
        }
    }
    finally {
        foreach ($comObject in @($task, $folder, $service)) {
            if ($comObject -and [Runtime.InteropServices.Marshal]::IsComObject($comObject)) {
                [Runtime.InteropServices.Marshal]::FinalReleaseComObject($comObject) | Out-Null
            }
        }
    }
}

function New-SupervisorPassword {
    $alphabet = '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz!@'
    $bytes = New-Object byte[] 124
    $characters = New-Object char[] 64
    $random = [Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $random.GetBytes($bytes)
        $characters[0] = 'A'
        $characters[1] = 'a'
        $characters[2] = '7'
        $characters[3] = '!'
        for ($index = 4; $index -lt $characters.Length; $index++) {
            $characters[$index] = $alphabet[[int]($bytes[$index - 4] % $alphabet.Length)]
        }
        for ($index = $characters.Length - 1; $index -gt 0; $index--) {
            $swapIndex = [int]($bytes[60 + ($characters.Length - 1 - $index)] % ($index + 1))
            $swap = $characters[$index]
            $characters[$index] = $characters[$swapIndex]
            $characters[$swapIndex] = $swap
        }
        return [string]::new($characters)
    }
    finally {
        $random.Dispose()
        [Array]::Clear($bytes, 0, $bytes.Length)
        [Array]::Clear($characters, 0, $characters.Length)
    }
}

function Add-ScopedDirectoryAccess {
    param(
        [string]$Path,
        [Security.Principal.SecurityIdentifier]$Sid,
        [Security.AccessControl.FileSystemRights]$Rights,
        [Security.AccessControl.InheritanceFlags]$Inheritance = [Security.AccessControl.InheritanceFlags]::None
    )
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Expected a non-reparse directory before setting task-account access: '$Path'."
    }
    $acl = Get-Acl -LiteralPath $Path -ErrorAction Stop
    $rule = [Security.AccessControl.FileSystemAccessRule]::new(
        $Sid, $Rights, $Inheritance, [Security.AccessControl.PropagationFlags]::None,
        [Security.AccessControl.AccessControlType]::Allow)
    $null = $acl.AddAccessRule($rule)
    Set-Acl -LiteralPath $Path -AclObject $acl -ErrorAction Stop
    return [pscustomobject]@{ Path = $Path; Rule = $rule }
}

function Ensure-ScopedDirectoryMetadataAccess {
    param(
        [string]$Path,
        [Security.Principal.SecurityIdentifier]$Sid
    )
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Expected a non-reparse directory before setting supervisor metadata access: '$Path'."
    }

    $rights = [Security.AccessControl.FileSystemRights]::ReadAttributes -bor
        [Security.AccessControl.FileSystemRights]::Traverse
    $acl = Get-Acl -LiteralPath $Path -ErrorAction Stop
    $allowedRights = [Security.AccessControl.FileSystemRights]0
    foreach ($entry in $acl.Access) {
        $entrySid = $null
        try {
            $entrySid = $entry.IdentityReference.Translate(
                [Security.Principal.SecurityIdentifier]).Value
        }
        catch [Security.Principal.IdentityNotMappedException] {
            continue
        }
        if ($entrySid -ne $Sid.Value) { continue }
        if ($entry.AccessControlType -eq [Security.AccessControl.AccessControlType]::Deny -and
            ($entry.FileSystemRights -band $rights) -ne [Security.AccessControl.FileSystemRights]0) {
            throw "A deny rule prevents the supervisor from reading metadata on '$Path'."
        }
        if ($entry.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and
            $entry.InheritanceFlags -eq [Security.AccessControl.InheritanceFlags]::None) {
            $allowedRights = $allowedRights -bor $entry.FileSystemRights
        }
    }
    if (($allowedRights -band $rights) -eq $rights) { return $false }

    $null = Add-ScopedDirectoryAccess -Path $Path -Sid $Sid -Rights $rights
    $verifiedAcl = Get-Acl -LiteralPath $Path -ErrorAction Stop
    $verifiedRights = [Security.AccessControl.FileSystemRights]0
    foreach ($entry in $verifiedAcl.Access) {
        $entrySid = $null
        try {
            $entrySid = $entry.IdentityReference.Translate(
                [Security.Principal.SecurityIdentifier]).Value
        }
        catch [Security.Principal.IdentityNotMappedException] {
            continue
        }
        if ($entrySid -eq $Sid.Value -and
            $entry.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and
            $entry.InheritanceFlags -eq [Security.AccessControl.InheritanceFlags]::None) {
            $verifiedRights = $verifiedRights -bor $entry.FileSystemRights
        }
    }
    if (($verifiedRights -band $rights) -ne $rights) {
        throw "Supervisor metadata access was not retained on '$Path'."
    }
    return $true
}

function Remove-ScopedDirectoryAccess {
    param([object[]]$Rules)
    for ($index = $Rules.Count - 1; $index -ge 0; $index--) {
        $entry = $Rules[$index]
        if (Test-Path -LiteralPath $entry.Path -PathType Container) {
            $acl = Get-Acl -LiteralPath $entry.Path -ErrorAction Stop
            $acl.RemoveAccessRuleSpecific($entry.Rule)
            Set-Acl -LiteralPath $entry.Path -AclObject $acl -ErrorAction Stop
        }
    }
}

function Remove-InstallerSupervisorAccount {
    param(
        [string]$UserName,
        [Security.Principal.SecurityIdentifier]$Sid,
        [string]$ExpectedDescription,
        [bool]$WasCreated,
        [bool]$RemoveBatchLogonRight
    )
    if (-not $WasCreated) { return }
    $account = Get-LocalUser -Name $UserName -ErrorAction Stop
    if ($account.Description -cne $ExpectedDescription) {
        throw "Refusing to remove '$UserName' because its description no longer matches this installer."
    }
    if ($Sid -and $account.SID.Value -ne $Sid.Value) {
        throw "Refusing to remove '$UserName' because its SID changed after creation."
    }
    $Sid = $account.SID
    if ($RemoveBatchLogonRight) {
        Remove-SupervisorBatchLogonRight -Sid $Sid
    }
    $groupSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-578')
    $member = @(Get-LocalGroupMember -SID $groupSid -ErrorAction Stop |
        Where-Object { $_.SID.Value -eq $Sid.Value })
    if ($member.Count -gt 0) {
        Remove-LocalGroupMember -SID $groupSid -Member $member[0] -ErrorAction Stop
    }
    Remove-LocalUser -Name $UserName -ErrorAction Stop
}

function Remove-InstallerOwnedDirectory {
    param([string]$Path)
    $resolvedPath = [IO.Path]::GetFullPath($Path)
    $expectedPath = [IO.Path]::GetFullPath((Join-Path $env:ProgramData 'RelayTestLab'))
    $stagingPrefix = $expectedPath + '.installing.'
    $validStagingName = $resolvedPath.StartsWith($stagingPrefix, [StringComparison]::OrdinalIgnoreCase) -and
        $resolvedPath.Substring($stagingPrefix.Length) -match '^[a-f0-9]{32}$'
    if (-not [string]::Equals($resolvedPath, $expectedPath, [StringComparison]::OrdinalIgnoreCase) -and
        -not $validStagingName) {
        throw 'Refusing to clean a path outside the fixed RelayTestLab installation directory.'
    }
    if (-not (Test-Path -LiteralPath $resolvedPath -PathType Container)) { return }
    $entries = @(Get-ChildItem -LiteralPath $resolvedPath -Force -Recurse -ErrorAction Stop)
    if ((Get-Item -LiteralPath $resolvedPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint -or
        @($entries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count -gt 0) {
        throw 'Refusing installer cleanup because the protected tree contains a reparse point.'
    }
    foreach ($entry in $entries) {
        if (-not $entry.PSIsContainer -and
            ($entry.Attributes -band [IO.FileAttributes]::ReadOnly)) {
            [IO.File]::SetAttributes($entry.FullName, [IO.FileAttributes]::Normal)
        }
    }
    [IO.Directory]::Delete($resolvedPath, $true)
}

function Add-DirectoryRule {
    param(
        [Security.AccessControl.DirectorySecurity]$Acl,
        [Security.Principal.SecurityIdentifier]$Sid,
        [Security.AccessControl.FileSystemRights]$Rights
    )
    $inherit = [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
        [Security.AccessControl.InheritanceFlags]::ObjectInherit
    $null = $Acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        $Sid, $Rights, $inherit, [Security.AccessControl.PropagationFlags]::None,
        [Security.AccessControl.AccessControlType]::Allow))
}

function New-ProtectedDirectory {
    param(
        [string]$Path,
        [Security.Principal.SecurityIdentifier]$SupervisorSid,
        [Security.AccessControl.FileSystemRights]$SupervisorRights
    )
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner($script:administratorsSid)
    Add-DirectoryRule -Acl $acl -Sid $script:administratorsSid -Rights ([Security.AccessControl.FileSystemRights]::FullControl)
    Add-DirectoryRule -Acl $acl -Sid $script:systemSid -Rights ([Security.AccessControl.FileSystemRights]::FullControl)
    Add-DirectoryRule -Acl $acl -Sid $SupervisorSid -Rights $SupervisorRights
    [IO.Directory]::CreateDirectory($Path, $acl) | Out-Null
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Installation directory cannot be a reparse point: '$Path'."
    }
}

function Protect-GuestCredential {
    param(
        [System.Management.Automation.PSCredential]$Credential,
        [string]$Path,
        [ValidateSet('Session', 'Runner')][string]$Role
    )
    if (-not $Credential -or $Credential.Password.Length -eq 0) {
        throw 'A nonempty PowerShell Direct credential is required.'
    }
    Add-Type -AssemblyName System.Security -ErrorAction Stop
    $usernameBytes = [Text.Encoding]::Unicode.GetBytes($Credential.UserName)
    $passwordCharacters = New-Object char[] $Credential.Password.Length
    $passwordBytes = $null
    $passwordPointer = [IntPtr]::Zero
    $payload = $null
    $encrypted = $null
    $entropy = [Text.Encoding]::UTF8.GetBytes("Relay.TestLab.PowerShellDirect.v1.$Role")
    $stream = $null
    $writer = $null
    try {
        $passwordPointer = [Runtime.InteropServices.Marshal]::SecureStringToGlobalAllocUnicode($Credential.Password)
        [Runtime.InteropServices.Marshal]::Copy($passwordPointer, $passwordCharacters, 0, $passwordCharacters.Length)
        $passwordBytes = [Text.Encoding]::Unicode.GetBytes($passwordCharacters)
        $stream = [IO.MemoryStream]::new()
        $writer = [IO.BinaryWriter]::new($stream, [Text.Encoding]::Unicode, $true)
        $writer.Write([int]1)
        $writer.Write([int]$usernameBytes.Length)
        $writer.Write($usernameBytes)
        $writer.Write([int]$passwordCharacters.Length)
        $writer.Write($passwordBytes)
        $writer.Flush()
        $payload = $stream.ToArray()
        $encrypted = [Security.Cryptography.ProtectedData]::Protect(
            $payload,
            $entropy,
            [Security.Cryptography.DataProtectionScope]::LocalMachine)
        [IO.File]::WriteAllBytes($Path, $encrypted)
    }
    finally {
        if ($writer) { $writer.Dispose() }
        if ($stream) { $stream.Dispose() }
        if ($passwordPointer -ne [IntPtr]::Zero) {
            [Runtime.InteropServices.Marshal]::ZeroFreeGlobalAllocUnicode($passwordPointer)
        }
        [Array]::Clear($usernameBytes, 0, $usernameBytes.Length)
        [Array]::Clear($passwordCharacters, 0, $passwordCharacters.Length)
        if ($passwordBytes) { [Array]::Clear($passwordBytes, 0, $passwordBytes.Length) }
        if ($payload) { [Array]::Clear($payload, 0, $payload.Length) }
        if ($encrypted) { [Array]::Clear($encrypted, 0, $encrypted.Length) }
        [Array]::Clear($entropy, 0, $entropy.Length)
    }
}

function Test-GuestConnection {
    param(
        [Guid]$VmId,
        [System.Management.Automation.PSCredential]$SessionCredential,
        [System.Management.Automation.PSCredential]$RunnerCredential,
        [string]$Root
    )
    $session = $null
    $runnerSession = $null
    try {
        $session = New-PSSession -VMId $VmId -Credential $SessionCredential -ErrorAction Stop
        $runnerSession = New-PSSession -VMId $VmId -Credential $RunnerCredential -ErrorAction Stop
        $sessionIdentity = Invoke-Command -Session $session -ErrorAction Stop -ScriptBlock {
            $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
            $principal = [Security.Principal.WindowsPrincipal]::new($identity)
            [pscustomobject]@{
                ComputerName = (Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop).Name
                IsAdministrator = ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or
                    @($identity.Groups | Where-Object { $_.Value -eq 'S-1-5-32-544' }).Count -gt 0)
            }
        }
        $runnerIdentity = Invoke-Command -Session $runnerSession -ErrorAction Stop -ScriptBlock {
            $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
            $principal = [Security.Principal.WindowsPrincipal]::new($identity)
            [pscustomobject]@{
                ComputerName = (Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop).Name
                Name = $identity.Name
                IsAdministrator = ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or
                    @($identity.Groups | Where-Object { $_.Value -eq 'S-1-5-32-544' }).Count -gt 0)
            }
        }
        if ($sessionIdentity.ComputerName -ne 'RELAY-TEST-LAB' -or
            -not $sessionIdentity.IsAdministrator) {
            throw 'The PowerShell Direct session credential must identify an administrator in RELAY-TEST-LAB.'
        }
        if ($runnerIdentity.ComputerName -ne 'RELAY-TEST-LAB' -or
            $runnerIdentity.Name -notmatch '\\RelayTestRunner$' -or
            $runnerIdentity.IsAdministrator) {
            throw 'The runner credential must identify the non-administrator RelayTestRunner in RELAY-TEST-LAB.'
        }
        $result = & (Join-Path $Root 'eng\TestLab.ps1') `
            -Session $session `
            -RunnerSession $runnerSession `
            -RepositoryRoot $Root `
            -InspectBaseline `
            -UseCurrentTestBaseline `
            -ConfirmNoHostDriveRedirection `
            -ConfirmOnlyDisposableGuestDisks
        if ($result.Result -ne 'PASS' -or
            $result.Scope -ne 'CurrentIsolationAndDefenderOnly' -or
            $result.CleanInstallationVerified -or
            $result.CheckpointRestored) {
            throw 'The read-only guest baseline check did not return its required bounded result.'
        }
        return $result
    }
    finally {
        if ($runnerSession) { Remove-PSSession -Session $runnerSession -ErrorAction Continue }
        if ($session) { Remove-PSSession -Session $session -ErrorAction Continue }
    }
}

$root = [IO.Path]::GetFullPath($RepositoryRoot)
if (-not (Test-Path -LiteralPath $root -PathType Container)) {
    throw "Repository root does not exist: '$root'."
}
foreach ($name in $approvedHashes.Keys) {
    $scriptName = switch ($name) {
        'Manager' { 'TestLabBridgeManager.ps1' }
        'Bridge' { 'TestLabBridge.ps1' }
        'TestLab' { 'TestLab.ps1' }
        'Start' { 'TestLabBridgeStart.ps1' }
        'Isolation' { 'TestLabVmIsolation.ps1' }
    }
    $sourcePath = Join-Path $root ('eng\' + $scriptName)
    if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf) -or
        (Get-FileSha256 -Path $sourcePath) -cne $approvedHashes[$name]) {
        throw "Approved Test Lab script hash mismatch: '$sourcePath'. Review the scripts before installation."
    }
}

$clientIdentity = [Security.Principal.WindowsIdentity]::GetCurrent()
$clientSid = $clientIdentity.User
$hyperVAdminsSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-578')
$script:administratorsSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$script:systemSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$supervisorUserName = 'RelayTestLabSvc'
$supervisorDescription = 'RELAY Test Lab 16.4 Supervisor'
$supervisorAccount = "$env:COMPUTERNAME\$supervisorUserName"
$taskName = 'RelayTestLab-16.4-Supervisor'
$taskDescription = 'Starts the fixed, protected RELAY Test Lab 16.4 supervisor for the existing VM.'
$installRoot = Join-Path $env:ProgramData 'RelayTestLab'
$artifactsRoot = Join-Path $root 'artifacts'
$supervisorMetadataRights = [Security.AccessControl.FileSystemRights]::ReadAttributes -bor
    [Security.AccessControl.FileSystemRights]::Traverse
if ($supervisorUserName.Length -gt 20 -or $supervisorDescription.Length -gt 48) {
    throw 'The supervisor local-account name or description exceeds Windows local-account limits.'
}
if ($taskName.Length -gt 238 -or $taskDescription.Length -gt 1024 -or $root.Length -ge 260) {
    throw 'A task name, description, or repository path exceeds supported Windows PowerShell 5.1/Task Scheduler limits.'
}

if ($GrantExistingTaskRunAccess -or $RepairStagingAccess) {
    $account = Get-LocalUserIfPresent -Name $supervisorUserName
    if (-not $account -or $account.Description -cne $supervisorDescription) {
        throw 'No matching RelayTestLab supervisor account exists; existing task permissions were not changed.'
    }
    $task = Get-ScheduledTaskIfPresent -Name $taskName
    if (-not $task) {
        throw 'The existing supervisor task was not found; no account, task, or VM was created or changed.'
    }
    if ($GrantExistingTaskRunAccess -and $task.State -eq 'Running') {
        throw 'The existing supervisor task is running; retry repair after it returns to Ready.'
    }
    if ($task.Principal.UserId -notmatch ('(^|\\)' + [regex]::Escape($supervisorUserName) + '$') -or
        $task.Principal.RunLevel -ne 'Limited' -or
        $task.Settings.MultipleInstances -ne 'IgnoreNew' -or
        @($task.Actions).Count -ne 1) {
        throw 'The existing task principal or action shape differs from the protected RelayTestLab supervisor.'
    }
    $taskAction = @($task.Actions)[0]
    $startPath = Join-Path $installRoot 'eng\TestLabBridgeStart.ps1'
    $expectedPowerShell = Join-Path $PSHOME 'powershell.exe'
    $quote = {
        param([string]$Value)
        '"' + $Value.Replace('"', '\"') + '"'
    }
    $legacyArguments = '-NoLogo -NoProfile -NonInteractive -File ' + (& $quote $startPath) +
        ' -RepositoryRoot ' + (& $quote $root) +
        ' -ProtectedRoot ' + (& $quote $installRoot)
    $expectedArguments = '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File ' +
        (& $quote $startPath) +
        ' -RepositoryRoot ' + (& $quote $root) +
        ' -ProtectedRoot ' + (& $quote $installRoot)
    $taskArgumentsMatchExpected = [string]::Equals($taskAction.Arguments, $expectedArguments,
        [StringComparison]::OrdinalIgnoreCase)
    $taskArgumentsMatchLegacy = [string]::Equals($taskAction.Arguments, $legacyArguments,
        [StringComparison]::OrdinalIgnoreCase)
    $taskArgumentsNeedUpdate = -not $taskArgumentsMatchExpected
    if ([string]::IsNullOrWhiteSpace([string]$taskAction.WorkingDirectory)) {
        throw 'The existing task working directory is empty.'
    }
    $taskWorkingDirectory = [IO.Path]::GetFullPath([string]$taskAction.WorkingDirectory)
    $taskWorkingDirectoryIsKnown = [string]::Equals($taskWorkingDirectory, $root,
        [StringComparison]::OrdinalIgnoreCase) -or
        [string]::Equals($taskWorkingDirectory, $installRoot, [StringComparison]::OrdinalIgnoreCase)
    if (-not [string]::Equals([IO.Path]::GetFullPath($taskAction.Execute), $expectedPowerShell,
            [StringComparison]::OrdinalIgnoreCase) -or
        -not $taskWorkingDirectoryIsKnown -or
        -not ($taskArgumentsMatchExpected -or $taskArgumentsMatchLegacy)) {
        throw 'The existing task executable, arguments, or working directory differ from the expected protected configuration.'
    }
    if ($taskArgumentsNeedUpdate -or
        -not [string]::Equals($taskWorkingDirectory, $installRoot, [StringComparison]::OrdinalIgnoreCase)) {
        $setLocalUserCommand = Get-Command Set-LocalUser -ErrorAction Stop
        $setScheduledTaskCommand = Get-Command Set-ScheduledTask -ErrorAction Stop
        foreach ($requiredParameter in @(
            @{ Command = $setLocalUserCommand; Name = 'Name' },
            @{ Command = $setLocalUserCommand; Name = 'Password' },
            @{ Command = $setScheduledTaskCommand; Name = 'TaskName' },
            @{ Command = $setScheduledTaskCommand; Name = 'Action' },
            @{ Command = $setScheduledTaskCommand; Name = 'User' },
            @{ Command = $setScheduledTaskCommand; Name = 'Password' }
        )) {
            if (-not $requiredParameter.Command.Parameters.ContainsKey($requiredParameter.Name)) {
                throw "The task-repair cmdlet is missing '$($requiredParameter.Name)'; no password or task settings were changed."
            }
        }
        $accountPrincipalPattern = '(^|\\)' + [regex]::Escape($supervisorUserName) + '$'
        $taskPath = [string]$task.TaskPath + [string]$task.TaskName
        $otherAccountTasks = @(Get-ScheduledTask -ErrorAction Stop | Where-Object {
            ([string]$_.TaskPath + [string]$_.TaskName) -ne $taskPath -and
            [string]$_.Principal.UserId -match $accountPrincipalPattern
        })
        $otherAccountServices = @(Get-CimInstance -ClassName Win32_Service -ErrorAction Stop |
            Where-Object { [string]$_.StartName -match $accountPrincipalPattern })
        if ($otherAccountTasks.Count -gt 0 -or $otherAccountServices.Count -gt 0) {
            throw 'The supervisor account is used by another task or service; refusing to rotate its password.'
        }
    }
    if (-not (Test-Path -LiteralPath $installRoot -PathType Container) -or
        ((Get-Item -LiteralPath $installRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The existing protected installation root is missing or unsafe.'
    }
    $configPath = Join-Path $installRoot 'config.json'
    if (-not (Test-Path -LiteralPath $configPath -PathType Leaf) -or
        ((Get-Item -LiteralPath $configPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The existing supervisor configuration is missing or unsafe.'
    }
    $config = Get-Content -LiteralPath $configPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    $sourceStartPath = Join-Path $root 'eng\TestLabBridgeStart.ps1'
    $configStartHash = [string]$config.ExpectedHashes.Start
    $protectedStartHash = Get-FileSha256 -Path $startPath
    $startSnapshotIsApproved = (
        $configStartHash -ceq $previousApprovedStartHash -and
        $protectedStartHash -ceq $previousApprovedStartHash) -or (
        $configStartHash -ceq $previousApprovedStartHash -and
        $protectedStartHash -ceq $approvedHashes.Start) -or (
        $configStartHash -ceq $approvedHashes.Start -and
        $protectedStartHash -ceq $approvedHashes.Start)
    if ($config.FormatVersion -ne 1 -or
        $config.VmName -cne 'RELAY TEST LAB' -or
        $config.SupervisorSid -cne $account.SID.Value -or
        $config.ClientUserSid -cne $clientSid.Value -or
        -not [string]::Equals([IO.Path]::GetFullPath([string]$config.RepositoryRoot), $root,
            [StringComparison]::OrdinalIgnoreCase) -or
        -not $startSnapshotIsApproved -or
        (Get-FileSha256 -Path $sourceStartPath) -cne $approvedHashes.Start) {
        throw 'The existing protected configuration does not match this user, repository, account, and approved supervisor.'
    }
    $hyperVMember = @(Get-LocalGroupMember -SID $hyperVAdminsSid -ErrorAction Stop |
        Where-Object { $_.SID.Value -eq $account.SID.Value })
    $administratorsSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $administratorMember = @(Get-LocalGroupMember -SID $administratorsSid -ErrorAction Stop |
        Where-Object { $_.SID.Value -eq $account.SID.Value })
    if ($hyperVMember.Count -ne 1 -or $administratorMember.Count -ne 0) {
        throw 'The existing supervisor account no longer has the expected bounded local-group membership.'
    }

    if ($RepairStagingAccess) {
        if ($taskArgumentsNeedUpdate -or
            -not [string]::Equals($taskWorkingDirectory, $installRoot, [StringComparison]::OrdinalIgnoreCase) -or
            $task.Principal.LogonType -ne 'Password' -or
            $task.Settings.MultipleInstances -ne 'IgnoreNew') {
            throw 'The existing supervisor task is not in the exact protected configuration required for staging-access repair.'
        }
        $repositoryMetadataAccessUpdated = Ensure-ScopedDirectoryMetadataAccess -Path $root -Sid $account.SID
        $artifactsMetadataAccessUpdated = Ensure-ScopedDirectoryMetadataAccess -Path $artifactsRoot -Sid $account.SID
        [pscustomobject]@{
            Result = 'STAGING_SOURCE_ACCESS_READY'
            TaskName = $taskName
            TaskState = $task.State
            SupervisorTaskPrincipal = $task.Principal.UserId
            RepositoryMetadataAccessUpdated = $repositoryMetadataAccessUpdated
            ArtifactsMetadataAccessUpdated = $artifactsMetadataAccessUpdated
            StagingMetadataAccessReady = $true
            VmCreated = $false
            VmChanged = $false
            BridgeRestarted = $false
        } | ConvertTo-Json -Depth 3
        return
    }

    $repositoryMetadataAccessUpdated = Ensure-ScopedDirectoryMetadataAccess -Path $root -Sid $account.SID
    $artifactsMetadataAccessUpdated = Ensure-ScopedDirectoryMetadataAccess -Path $artifactsRoot -Sid $account.SID
    $supervisorStartScriptUpdated = Update-ProtectedSupervisorStart `
        -SourcePath $sourceStartPath `
        -ProtectedRoot $installRoot `
        -Config $config `
        -PreviousHash $previousApprovedStartHash `
        -ExpectedHash $approvedHashes.Start
    $batchLogonRightAdded = $false
    $taskActionUpdated = $false
    $taskWorkingDirectoryUpdated = $false
    $supervisorPassword = $null
    $supervisorSecurePassword = $null
    $supervisorPasswordRotated = $false
    $taskCredentialsUpdated = $false
    try {
        $batchLogonRightAdded = Add-SupervisorBatchLogonRight -Sid $account.SID
        if ($taskArgumentsNeedUpdate -or
            -not [string]::Equals($taskWorkingDirectory, $installRoot, [StringComparison]::OrdinalIgnoreCase)) {
            $supervisorPassword = New-SupervisorPassword
            $supervisorSecurePassword = ConvertTo-SecureString -String $supervisorPassword -AsPlainText -Force
            Set-LocalUser -Name $supervisorUserName -Password $supervisorSecurePassword `
                -ErrorAction Stop | Out-Null
            $supervisorPasswordRotated = $true
            $updatedAction = New-ScheduledTaskAction -Execute $expectedPowerShell `
                -Argument $expectedArguments -WorkingDirectory $installRoot
            Set-ScheduledTask -TaskName $taskName -Action $updatedAction `
                -User $supervisorAccount -Password $supervisorPassword -ErrorAction Stop | Out-Null
            $taskCredentialsUpdated = $true
            $taskActionUpdated = $true
            $taskWorkingDirectoryUpdated = -not [string]::Equals($taskWorkingDirectory, $installRoot,
                [StringComparison]::OrdinalIgnoreCase)
            $task = Get-ScheduledTask -TaskName $taskName -ErrorAction Stop
            if (@($task.Actions).Count -ne 1) {
                throw 'The existing supervisor task action count changed unexpectedly.'
            }
            $taskAction = @($task.Actions)[0]
            if (-not [string]::Equals([IO.Path]::GetFullPath($taskAction.Execute), $expectedPowerShell,
                    [StringComparison]::OrdinalIgnoreCase) -or
                -not [string]::Equals([IO.Path]::GetFullPath($taskAction.WorkingDirectory), $installRoot,
                    [StringComparison]::OrdinalIgnoreCase) -or
                -not [string]::Equals($taskAction.Arguments, $expectedArguments,
                    [StringComparison]::OrdinalIgnoreCase)) {
                throw 'The existing supervisor task did not retain its exact action with the protected working directory.'
            }
            if ($task.Principal.LogonType -ne 'Password' -or
                $task.Principal.RunLevel -ne 'Limited' -or
                $task.Settings.MultipleInstances -ne 'IgnoreNew') {
                throw 'The repaired task principal or execution policy changed unexpectedly.'
            }
        }
        Set-TaskClientRunAccess -TaskName $taskName -ClientSid $clientSid
    }
    catch {
        if ($supervisorPasswordRotated -and -not $taskCredentialsUpdated) {
            throw "Existing-task repair is incomplete: the dedicated account password was rotated, but Task Scheduler credentials were not confirmed. Rerun this repair to synchronize the same account and task. Details: $($_.Exception.Message)"
        }
        if ($supervisorStartScriptUpdated -or $taskCredentialsUpdated -or $batchLogonRightAdded) {
            throw "Existing-task repair is incomplete but safely retryable; rerun this repair to verify the existing account and task. Details: $($_.Exception.Message)"
        }
        throw
    }
    finally {
        if ($supervisorSecurePassword) { $supervisorSecurePassword.Dispose() }
        $supervisorPassword = $null
    }
    [pscustomobject]@{
        Result = 'TASK_ACCESS_AND_BATCH_LOGON_READY'
        TaskName = $taskName
        ClientUser = $clientIdentity.Name
        ClientTaskRights = 'ReadAndRun'
        SupervisorTaskPrincipal = $task.Principal.UserId
        SupervisorWorkingDirectory = $installRoot
        SupervisorExecutionPolicy = 'RemoteSigned'
        SupervisorStartScriptUpdated = $supervisorStartScriptUpdated
        RepositoryMetadataAccessUpdated = $repositoryMetadataAccessUpdated
        ArtifactsMetadataAccessUpdated = $artifactsMetadataAccessUpdated
        StagingMetadataAccessReady = $true
        ActionUpdated = $taskActionUpdated
        WorkingDirectoryUpdated = $taskWorkingDirectoryUpdated
        BatchLogonRightAdded = $batchLogonRightAdded
        VmCreated = $false
        VmChanged = $false
    } | ConvertTo-Json -Depth 3
    return
}

$vms = @(Get-VM -Name 'RELAY TEST LAB' -ErrorAction Stop)
if ($vms.Count -ne 1 -or $vms[0].Generation -ne 2) {
    throw 'Expected exactly one existing Generation 2 RELAY TEST LAB VM.'
}
$vm = $vms[0]
$isolationSourcePath = Join-Path $root 'eng\TestLabVmIsolation.ps1'
$isolationBytes = [IO.File]::ReadAllBytes($isolationSourcePath)
$isolationSource = [Text.UTF8Encoding]::new($false, $true).GetString($isolationBytes).TrimStart([char]0xFEFF)
$isolationScript = [scriptblock]::Create($isolationSource)
[Array]::Clear($isolationBytes, 0, $isolationBytes.Length)
$vm = & $isolationScript -VmId $vm.Id
if (Test-Path -LiteralPath $installRoot) {
    throw "Install directory already exists and will not be overwritten: '$installRoot'."
}
$existingTask = Get-ScheduledTaskIfPresent -Name $taskName
if ($existingTask) { throw 'A Test Lab supervisor task already exists; refusing to overwrite it.' }
if (Get-LocalUserIfPresent -Name $supervisorUserName) {
    throw "Local account '$supervisorUserName' already exists; refusing to reuse or modify it."
}

$sessionCredential = Get-Credential -Message 'Enter the local guest administrator credential for the restricted PowerShell Direct control session. It is DPAPI-protected and never logged.'
if (-not $sessionCredential) { throw 'The PowerShell Direct control credential was not provided.' }
$runnerCredential = Get-Credential -Message 'Enter the non-administrator RELAY-TEST-LAB\RelayTestRunner credential. It is DPAPI-protected and never logged.'
if (-not $runnerCredential) {
    if ($sessionCredential.Password) { $sessionCredential.Password.Dispose() }
    throw 'The non-administrator runner credential was not provided.'
}
if ($sessionCredential.UserName -eq $runnerCredential.UserName) {
    $sessionCredential.Password.Dispose()
    $runnerCredential.Password.Dispose()
    throw 'The control and runner credentials must identify separate guest accounts.'
}
if ($vm.State -eq 'Off' -or $vm.State -eq 'Saved') {
    Start-VM -VM $vm -ErrorAction Stop | Out-Null
}
elseif ($vm.State -eq 'Paused') {
    Resume-VM -VM $vm -ErrorAction Stop | Out-Null
}
$vmStartDeadline = [DateTime]::UtcNow.AddMinutes(5)
do {
    Start-Sleep -Seconds 5
    $vm = Get-VM -Id $vm.Id -ErrorAction Stop
} while ($vm.State -ne 'Running' -and [DateTime]::UtcNow -lt $vmStartDeadline)
if ($vm.State -ne 'Running') {
    throw "Existing Test Lab VM did not reach Running (state '$($vm.State)')."
}
$vm = & $isolationScript -VmId $vm.Id
$baseline = Test-GuestConnection -VmId $vm.Id -SessionCredential $sessionCredential `
    -RunnerCredential $runnerCredential -Root $root

$stagingRoot = Join-Path $env:ProgramData ('RelayTestLab.installing.' + [Guid]::NewGuid().ToString('N'))
$engRoot = Join-Path $stagingRoot 'eng'
$stateRoot = Join-Path $stagingRoot 'state'
$logsRoot = Join-Path $stagingRoot 'logs'
$supervisorSid = $null
$supervisorCreated = $false
$batchLogonRightAdded = $false
$repoAccessRules = [Collections.Generic.List[object]]::new()
$supervisorPassword = $null
$supervisorSecurePassword = $null

try {
    if (Get-LocalUserIfPresent -Name $supervisorUserName) {
        throw "Local account '$supervisorUserName' already exists; refusing to reuse or modify it."
    }
    $supervisorPassword = New-SupervisorPassword
    $supervisorSecurePassword = ConvertTo-SecureString -String $supervisorPassword -AsPlainText -Force
    New-LocalUser -Name $supervisorUserName `
        -Password $supervisorSecurePassword `
        -PasswordNeverExpires `
        -UserMayNotChangePassword `
        -AccountNeverExpires `
        -Description $supervisorDescription `
        -ErrorAction Stop | Out-Null
    $supervisorCreated = $true
    $supervisorSid = (Get-LocalUser -Name $supervisorUserName -ErrorAction Stop).SID
    Add-LocalGroupMember -SID $hyperVAdminsSid -Member $supervisorAccount -ErrorAction Stop
    $batchLogonRightAdded = Add-SupervisorBatchLogonRight -Sid $supervisorSid

    $supervisorRead = [Security.AccessControl.FileSystemRights]::ReadAndExecute
    $supervisorModify = [Security.AccessControl.FileSystemRights]::Modify
    New-ProtectedDirectory -Path $stagingRoot -SupervisorSid $supervisorSid -SupervisorRights $supervisorRead
    New-ProtectedDirectory -Path $engRoot -SupervisorSid $supervisorSid -SupervisorRights $supervisorRead
    New-ProtectedDirectory -Path $stateRoot -SupervisorSid $supervisorSid -SupervisorRights $supervisorModify
    New-ProtectedDirectory -Path $logsRoot -SupervisorSid $supervisorSid -SupervisorRights $supervisorModify

    $distributionRoot = Join-Path $artifactsRoot 'distribution'
    $inputsRoot = Join-Path $artifactsRoot 'testlab-inputs'
    $testArtifactsRoot = Join-Path $artifactsRoot 'testlab'
    foreach ($requiredPath in @($distributionRoot, $inputsRoot)) {
        if (-not (Test-Path -LiteralPath $requiredPath -PathType Container)) {
            throw "Required Test Lab content directory is missing: '$requiredPath'."
        }
    }
    if (-not (Test-Path -LiteralPath $testArtifactsRoot -PathType Container)) {
        [IO.Directory]::CreateDirectory($testArtifactsRoot) | Out-Null
    }
    $repoAccessRules.Add((Add-ScopedDirectoryAccess -Path $root -Sid $supervisorSid `
        -Rights $supervisorMetadataRights))
    $repoAccessRules.Add((Add-ScopedDirectoryAccess -Path $artifactsRoot -Sid $supervisorSid `
        -Rights $supervisorMetadataRights))
    $repoAccessRules.Add((Add-ScopedDirectoryAccess -Path (Join-Path $root 'eng') -Sid $supervisorSid `
        -Rights $supervisorRead -Inheritance ([Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
            [Security.AccessControl.InheritanceFlags]::ObjectInherit)))
    $repoAccessRules.Add((Add-ScopedDirectoryAccess -Path $distributionRoot -Sid $supervisorSid `
        -Rights $supervisorRead -Inheritance ([Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
            [Security.AccessControl.InheritanceFlags]::ObjectInherit)))
    $repoAccessRules.Add((Add-ScopedDirectoryAccess -Path $inputsRoot -Sid $supervisorSid `
        -Rights $supervisorRead -Inheritance ([Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
            [Security.AccessControl.InheritanceFlags]::ObjectInherit)))
    $repoAccessRules.Add((Add-ScopedDirectoryAccess -Path $testArtifactsRoot -Sid $supervisorSid `
        -Rights $supervisorModify -Inheritance ([Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
            [Security.AccessControl.InheritanceFlags]::ObjectInherit)))

    $sourceFiles = [ordered]@{
        'TestLabBridgeManager.ps1' = 'Manager'
        'TestLabBridge.ps1' = 'Bridge'
        'TestLab.ps1' = 'TestLab'
        'TestLabBridgeStart.ps1' = 'Start'
        'TestLabVmIsolation.ps1' = 'Isolation'
    }
    foreach ($file in $sourceFiles.Keys) {
        $sourcePath = Join-Path $root ('eng\' + $file)
        $destinationPath = Join-Path $engRoot $file
        [IO.File]::Copy($sourcePath, $destinationPath, $false)
        if ((Get-FileSha256 -Path $destinationPath) -cne $approvedHashes[$sourceFiles[$file]]) {
            throw "Protected copy verification failed: '$file'."
        }
        [IO.File]::SetAttributes($destinationPath, [IO.FileAttributes]::ReadOnly)
    }

    $config = [pscustomobject]@{
        FormatVersion = 1
        VmName = $vm.Name
        VmId = [string]$vm.Id
        SupervisorUser = $supervisorAccount
        SupervisorSid = $supervisorSid.Value
        ClientUser = $clientIdentity.Name
        ClientUserSid = $clientSid.Value
        RepositoryRoot = $root
        ExpectedHashes = [pscustomobject]@{
            Manager = $approvedHashes.Manager
            Bridge = $approvedHashes.Bridge
            TestLab = $approvedHashes.TestLab
            Start = $approvedHashes.Start
            Isolation = $approvedHashes.Isolation
        }
    }
    $configPath = Join-Path $stagingRoot 'config.json'
    [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json -Depth 4),
        [Text.UTF8Encoding]::new($false))
    Protect-GuestCredential -Credential $sessionCredential `
        -Path (Join-Path $stagingRoot 'session-credentials.bin') -Role Session
    Protect-GuestCredential -Credential $runnerCredential `
        -Path (Join-Path $stagingRoot 'runner-credentials.bin') -Role Runner
    [IO.Directory]::Move($stagingRoot, $installRoot)
}
catch {
    $failure = $_
    if ($sessionCredential -and $sessionCredential.Password) { $sessionCredential.Password.Dispose() }
    if ($runnerCredential -and $runnerCredential.Password) { $runnerCredential.Password.Dispose() }
    if ($supervisorSecurePassword) { $supervisorSecurePassword.Dispose() }
    $supervisorPassword = $null
    try { Remove-ScopedDirectoryAccess -Rules $repoAccessRules.ToArray() }
    catch { throw "Installation failed and repository ACL rollback also failed: $($_.Exception.Message)" }
    if (Test-Path -LiteralPath $stagingRoot -PathType Container) {
        try { Remove-InstallerOwnedDirectory -Path $stagingRoot }
        catch { throw "Installation failed and its protected directory could not be safely cleaned: $($_.Exception.Message)" }
    }
    try { Remove-InstallerSupervisorAccount -UserName $supervisorUserName `
        -Sid $supervisorSid -ExpectedDescription $supervisorDescription -WasCreated $supervisorCreated `
        -RemoveBatchLogonRight $batchLogonRightAdded }
    catch { throw "Installation failed and supervisor account rollback also failed: $($_.Exception.Message)" }
    throw $failure
}

$engRoot = Join-Path $installRoot 'eng'
$stateRoot = Join-Path $installRoot 'state'
$logsRoot = Join-Path $installRoot 'logs'

$taskRegistered = $false
try {
$powershellPath = Join-Path $PSHOME 'powershell.exe'
$startPath = Join-Path $engRoot 'TestLabBridgeStart.ps1'
$quote = {
    param([string]$Value)
    '"' + $Value.Replace('"', '\"') + '"'
}
$arguments = '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File ' +
    (& $quote $startPath) +
    ' -RepositoryRoot ' + (& $quote $root) +
    ' -ProtectedRoot ' + (& $quote $installRoot)
if ($powershellPath.Length -ge 260 -or $startPath.Length -ge 260 -or $arguments.Length -ge 32767) {
    throw 'The supervisor task executable path or argument string exceeds supported Windows limits.'
}
$action = New-ScheduledTaskAction -Execute $powershellPath -Argument $arguments -WorkingDirectory $installRoot
$trigger = New-ScheduledTaskTrigger -AtStartup
$settings = New-ScheduledTaskSettingsSet `
    -MultipleInstances IgnoreNew `
    -StartWhenAvailable `
    -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -RestartCount 3 `
    -RestartInterval (New-TimeSpan -Minutes 1)

    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger `
        -User $supervisorAccount -Password $supervisorPassword -RunLevel Limited -Settings $settings `
        -Description $taskDescription `
        -ErrorAction Stop | Out-Null
    $taskRegistered = $true
    Set-TaskClientRunAccess -TaskName $taskName -ClientSid $clientSid
    $supervisorPassword = $null
    if ($supervisorSecurePassword) {
        $supervisorSecurePassword.Dispose()
        $supervisorSecurePassword = $null
    }
}
catch {
    $failure = $_
    try {
        $task = Get-ScheduledTaskIfPresent -Name $taskName
        if ($task -and -not $taskRegistered) {
            throw 'The supervisor task appeared unexpectedly; refusing to stop or unregister a task this installer did not create.'
        }
        if ($task) {
            if ($task.State -eq 'Running') {
                Stop-ScheduledTask -TaskName $taskName -ErrorAction Stop
                $stopDeadline = [DateTime]::UtcNow.AddSeconds(30)
                do {
                    Start-Sleep -Seconds 1
                    $task = Get-ScheduledTask -TaskName $taskName -ErrorAction Stop
                } while ($task.State -eq 'Running' -and [DateTime]::UtcNow -lt $stopDeadline)
                if ($task.State -eq 'Running') {
                    throw 'The supervisor task did not stop; preserving its protected files.'
                }
            }
            Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction Stop
        }
        Remove-InstallerOwnedDirectory -Path $installRoot
        Remove-ScopedDirectoryAccess -Rules $repoAccessRules.ToArray()
        Remove-InstallerSupervisorAccount -UserName $supervisorUserName `
            -Sid $supervisorSid -ExpectedDescription $supervisorDescription `
            -WasCreated $supervisorCreated -RemoveBatchLogonRight $batchLogonRightAdded
    }
    catch {
        throw "Installation failed: $($failure.Exception.Message) Cleanup also failed: $($_.Exception.Message)"
    }
    throw $failure
}
finally {
    if ($sessionCredential -and $sessionCredential.Password) { $sessionCredential.Password.Dispose() }
    if ($runnerCredential -and $runnerCredential.Password) { $runnerCredential.Password.Dispose() }
    if ($supervisorSecurePassword) { $supervisorSecurePassword.Dispose() }
    $supervisorPassword = $null
    $sessionCredential = $null
    $runnerCredential = $null
}

[pscustomobject]@{
    Result = 'INSTALLED'
    TaskName = $taskName
    TaskPrincipal = $supervisorAccount
    ClientUser = $clientIdentity.Name
    ClientTaskRights = 'ReadAndRun'
    SupervisorGroup = 'Hyper-V Administrators'
    TaskRunLevel = 'Limited'
    VmId = [string]$vm.Id
    BaselineScope = $baseline.Scope
    CleanInstallationVerified = $false
    CheckpointRestored = $false
    ProtectedRoot = $installRoot
    BridgeStatus = 'NOT_STARTED'
    BridgeStartMode = 'OnDemandAndAtStartup'
    CheckpointRestoreAvailable = $false
} | ConvertTo-Json -Depth 4
