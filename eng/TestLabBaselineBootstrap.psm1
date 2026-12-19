Set-StrictMode -Version Latest

$script:unattendNamespace = 'urn:schemas-microsoft-com:unattend'
$script:wcmNamespace = 'http://schemas.microsoft.com/WMIConfig/2002/State'

function New-RelayTestLabPassword {
    [CmdletBinding()]
    param(
        [Parameter()]
        [ValidateRange(24, 128)]
        [int]$Length = 48
    )

    $alphabet = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^*-_=+'
    $bytes = New-Object byte[] ($Length * 2)
    $characters = New-Object char[] $Length
    $random = [Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $random.GetBytes($bytes)
        $characters[0] = 'A'
        $characters[1] = 'a'
        $characters[2] = '7'
        $characters[3] = '!'
        $alphabetLimit = 256 - (256 % $alphabet.Length)
        for ($index = 4; $index -lt $Length; $index++) {
            $sample = [int]$bytes[$index]
            while ($sample -ge $alphabetLimit) {
                $random.GetBytes($bytes)
                $sample = [int]$bytes[$index]
            }
            $characters[$index] = $alphabet[$sample % $alphabet.Length]
        }
        for ($index = $Length - 1; $index -gt 0; $index--) {
            $swapLimit = 256 - (256 % ($index + 1))
            $sampleIndex = $Length + ($Length - 1 - $index)
            $sample = [int]$bytes[$sampleIndex]
            while ($sample -ge $swapLimit) {
                $random.GetBytes($bytes)
                $sample = [int]$bytes[$sampleIndex]
            }
            $swapIndex = $sample % ($index + 1)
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

function ConvertTo-RelayTestLabUnattendPassword {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [ValidateNotNullOrEmpty()]
        [string]$Password
    )

    $bytes = [Text.Encoding]::Unicode.GetBytes($Password + 'Password')
    try {
        return [Convert]::ToBase64String($bytes)
    }
    finally {
        [Array]::Clear($bytes, 0, $bytes.Length)
    }
}

function Add-RelayUnattendElement {
    param(
        [Parameter(Mandatory = $true)][xml]$Document,
        [Parameter(Mandatory = $true)][System.Xml.XmlNode]$Parent,
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter()][AllowEmptyString()][string]$Value = ''
    )

    $element = $Document.CreateElement('', $Name, $script:unattendNamespace)
    if ($Value.Length -gt 0) { $element.InnerText = $Value }
    [void]$Parent.AppendChild($element)
    return $element
}

function Add-RelayUnattendComponent {
    param(
        [Parameter(Mandatory = $true)][xml]$Document,
        [Parameter(Mandatory = $true)][System.Xml.XmlNode]$Settings,
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter()][string]$Architecture = 'amd64'
    )

    $component = $Document.CreateElement('', 'component', $script:unattendNamespace)
    $component.SetAttribute('name', $Name)
    $component.SetAttribute('processorArchitecture', $Architecture)
    $component.SetAttribute('publicKeyToken', '31bf3856ad364e35')
    $component.SetAttribute('language', 'neutral')
    $component.SetAttribute('versionScope', 'nonSxS')
    [void]$Settings.AppendChild($component)
    return $component
}

function Add-RelayWcmAction {
    param(
        [Parameter(Mandatory = $true)][xml]$Document,
        [Parameter(Mandatory = $true)][System.Xml.XmlElement]$Element
    )

    $attribute = $Document.CreateAttribute('wcm', 'action', $script:wcmNamespace)
    $attribute.Value = 'add'
    [void]$Element.Attributes.Append($attribute)
}

function Add-RelayUnattendLocalAccount {
    param(
        [Parameter(Mandatory = $true)][xml]$Document,
        [Parameter(Mandatory = $true)][System.Xml.XmlNode]$LocalAccounts,
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$DisplayName,
        [Parameter(Mandatory = $true)][string]$Group,
        [Parameter(Mandatory = $true)][string]$Password
    )

    $account = $Document.CreateElement('', 'LocalAccount', $script:unattendNamespace)
    Add-RelayWcmAction -Document $Document -Element $account
    [void]$LocalAccounts.AppendChild($account)
    [void](Add-RelayUnattendElement -Document $Document -Parent $account -Name 'Name' -Value $Name)
    [void](Add-RelayUnattendElement -Document $Document -Parent $account -Name 'DisplayName' -Value $DisplayName)
    [void](Add-RelayUnattendElement -Document $Document -Parent $account -Name 'Group' -Value $Group)
    $passwordNode = Add-RelayUnattendElement -Document $Document -Parent $account -Name 'Password'
    [void](Add-RelayUnattendElement -Document $Document -Parent $passwordNode -Name 'Value' `
        -Value (ConvertTo-RelayTestLabUnattendPassword -Password $Password))
    [void](Add-RelayUnattendElement -Document $Document -Parent $passwordNode -Name 'PlainText' -Value 'false')
}

function New-RelayTestLabUnattendXml {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][ValidateNotNullOrEmpty()][string]$AdministratorPassword,
        [Parameter(Mandatory = $true)][ValidateNotNullOrEmpty()][string]$RunnerPassword
    )

    if ($AdministratorPassword -ceq $RunnerPassword) {
        throw 'Bootstrap administrator and runner passwords must be different.'
    }
    foreach ($password in @($AdministratorPassword, $RunnerPassword)) {
        if ($password.Length -lt 14 -or $password -notmatch '[A-Z]' -or
            $password -notmatch '[a-z]' -or $password -notmatch '[0-9]' -or
            $password -notmatch '[^A-Za-z0-9]') {
            throw 'Bootstrap passwords must meet the configured local account complexity requirements.'
        }
    }

    $document = [xml]::new()
    $declaration = $document.CreateXmlDeclaration('1.0', 'utf-8', $null)
    [void]$document.AppendChild($declaration)
    $root = $document.CreateElement('', 'unattend', $script:unattendNamespace)
    $namespaceAttribute = $document.CreateAttribute('xmlns', 'wcm', 'http://www.w3.org/2000/xmlns/')
    $namespaceAttribute.Value = $script:wcmNamespace
    [void]$root.Attributes.Append($namespaceAttribute)
    [void]$document.AppendChild($root)

    $windowsPe = Add-RelayUnattendElement -Document $document -Parent $root -Name 'settings'
    $windowsPe.SetAttribute('pass', 'windowsPE')
    $international = Add-RelayUnattendComponent -Document $document -Settings $windowsPe `
        -Name 'Microsoft-Windows-International-Core-WinPE'
    $setupLanguage = Add-RelayUnattendElement -Document $document -Parent $international -Name 'SetupUILanguage'
    [void](Add-RelayUnattendElement -Document $document -Parent $setupLanguage -Name 'UILanguage' -Value 'pl-PL')
    foreach ($setting in @('InputLocale', 'SystemLocale', 'UILanguage', 'UserLocale')) {
        [void](Add-RelayUnattendElement -Document $document -Parent $international -Name $setting -Value 'pl-PL')
    }

    $setup = Add-RelayUnattendComponent -Document $document -Settings $windowsPe `
        -Name 'Microsoft-Windows-Setup'
    $diskConfiguration = Add-RelayUnattendElement -Document $document -Parent $setup -Name 'DiskConfiguration'
    $disk = $document.CreateElement('', 'Disk', $script:unattendNamespace)
    Add-RelayWcmAction -Document $document -Element $disk
    [void]$diskConfiguration.AppendChild($disk)
    [void](Add-RelayUnattendElement -Document $document -Parent $disk -Name 'DiskID' -Value '0')
    [void](Add-RelayUnattendElement -Document $document -Parent $disk -Name 'WillWipeDisk' -Value 'true')
    $createPartitions = Add-RelayUnattendElement -Document $document -Parent $disk -Name 'CreatePartitions'
    foreach ($partition in @(
        [pscustomobject]@{ Order = '1'; Type = 'EFI'; Size = '260'; Extend = '' },
        [pscustomobject]@{ Order = '2'; Type = 'MSR'; Size = '16'; Extend = '' },
        [pscustomobject]@{ Order = '3'; Type = 'Primary'; Size = ''; Extend = 'true' }
    )) {
        $entry = $document.CreateElement('', 'CreatePartition', $script:unattendNamespace)
        Add-RelayWcmAction -Document $document -Element $entry
        [void]$createPartitions.AppendChild($entry)
        [void](Add-RelayUnattendElement -Document $document -Parent $entry -Name 'Order' -Value $partition.Order)
        [void](Add-RelayUnattendElement -Document $document -Parent $entry -Name 'Type' -Value $partition.Type)
        if (-not [string]::IsNullOrWhiteSpace($partition.Size)) {
            [void](Add-RelayUnattendElement -Document $document -Parent $entry -Name 'Size' -Value $partition.Size)
        }
        if (-not [string]::IsNullOrWhiteSpace($partition.Extend)) {
            [void](Add-RelayUnattendElement -Document $document -Parent $entry -Name 'Extend' -Value $partition.Extend)
        }
    }
    $modifyPartitions = Add-RelayUnattendElement -Document $document -Parent $disk -Name 'ModifyPartitions'
    foreach ($partition in @(
        [pscustomobject]@{ Order = '1'; Id = '1'; Format = 'FAT32'; Label = 'System'; Letter = '' },
        [pscustomobject]@{ Order = '2'; Id = '3'; Format = 'NTFS'; Label = 'Windows'; Letter = 'W' }
    )) {
        $entry = $document.CreateElement('', 'ModifyPartition', $script:unattendNamespace)
        Add-RelayWcmAction -Document $document -Element $entry
        [void]$modifyPartitions.AppendChild($entry)
        [void](Add-RelayUnattendElement -Document $document -Parent $entry -Name 'Order' -Value $partition.Order)
        [void](Add-RelayUnattendElement -Document $document -Parent $entry -Name 'PartitionID' -Value $partition.Id)
        [void](Add-RelayUnattendElement -Document $document -Parent $entry -Name 'Format' -Value $partition.Format)
        [void](Add-RelayUnattendElement -Document $document -Parent $entry -Name 'Label' -Value $partition.Label)
        if ($partition.Letter) {
            [void](Add-RelayUnattendElement -Document $document -Parent $entry -Name 'Letter' -Value $partition.Letter)
        }
        [void](Add-RelayUnattendElement -Document $document -Parent $entry -Name 'WillWipePartition' -Value 'false')
    }
    $imageInstall = Add-RelayUnattendElement -Document $document -Parent $setup -Name 'ImageInstall'
    $osImage = Add-RelayUnattendElement -Document $document -Parent $imageInstall -Name 'OSImage'
    $installFrom = Add-RelayUnattendElement -Document $document -Parent $osImage -Name 'InstallFrom'
    $metadata = $document.CreateElement('', 'MetaData', $script:unattendNamespace)
    Add-RelayWcmAction -Document $document -Element $metadata
    [void]$installFrom.AppendChild($metadata)
    [void](Add-RelayUnattendElement -Document $document -Parent $metadata -Name 'Key' -Value '/IMAGE/INDEX')
    [void](Add-RelayUnattendElement -Document $document -Parent $metadata -Name 'Value' -Value '5')
    $installTo = Add-RelayUnattendElement -Document $document -Parent $osImage -Name 'InstallTo'
    [void](Add-RelayUnattendElement -Document $document -Parent $installTo -Name 'DiskID' -Value '0')
    [void](Add-RelayUnattendElement -Document $document -Parent $installTo -Name 'PartitionID' -Value '3')
    [void](Add-RelayUnattendElement -Document $document -Parent $osImage -Name 'WillShowUI' -Value 'OnError')
    $userData = Add-RelayUnattendElement -Document $document -Parent $setup -Name 'UserData'
    [void](Add-RelayUnattendElement -Document $document -Parent $userData -Name 'AcceptEula' -Value 'true')

    $specialize = Add-RelayUnattendElement -Document $document -Parent $root -Name 'settings'
    $specialize.SetAttribute('pass', 'specialize')
    $shellSetup = Add-RelayUnattendComponent -Document $document -Settings $specialize `
        -Name 'Microsoft-Windows-Shell-Setup'
    [void](Add-RelayUnattendElement -Document $document -Parent $shellSetup -Name 'ComputerName' -Value 'RELAY-TEST-LAB')
    [void](Add-RelayUnattendElement -Document $document -Parent $shellSetup -Name 'TimeZone' `
        -Value 'Central European Standard Time')

    $oobe = Add-RelayUnattendElement -Document $document -Parent $root -Name 'settings'
    $oobe.SetAttribute('pass', 'oobeSystem')
    $oobeInternational = Add-RelayUnattendComponent -Document $document -Settings $oobe `
        -Name 'Microsoft-Windows-International-Core'
    foreach ($setting in @('InputLocale', 'SystemLocale', 'UILanguage', 'UserLocale')) {
        [void](Add-RelayUnattendElement -Document $document -Parent $oobeInternational -Name $setting -Value 'pl-PL')
    }
    $oobeShell = Add-RelayUnattendComponent -Document $document -Settings $oobe `
        -Name 'Microsoft-Windows-Shell-Setup'
    $oobeSettings = Add-RelayUnattendElement -Document $document -Parent $oobeShell -Name 'OOBE'
    foreach ($setting in @('HideEULAPage', 'HideLocalAccountScreen', 'HideOnlineAccountScreens', 'HideWirelessSetupInOOBE')) {
        [void](Add-RelayUnattendElement -Document $document -Parent $oobeSettings -Name $setting -Value 'true')
    }
    [void](Add-RelayUnattendElement -Document $document -Parent $oobeSettings -Name 'ProtectYourPC' -Value '3')
    $userAccounts = Add-RelayUnattendElement -Document $document -Parent $oobeShell -Name 'UserAccounts'
    $localAccounts = Add-RelayUnattendElement -Document $document -Parent $userAccounts -Name 'LocalAccounts'
    Add-RelayUnattendLocalAccount -Document $document -LocalAccounts $localAccounts `
        -Name 'RelayLabAdmin' -DisplayName 'RELAY Test Lab Administrator' `
        -Group 'Administrators' -Password $AdministratorPassword
    Add-RelayUnattendLocalAccount -Document $document -LocalAccounts $localAccounts `
        -Name 'RelayTestRunner' -DisplayName 'RELAY Test Runner' `
        -Group 'Users' -Password $RunnerPassword
    $autoLogon = Add-RelayUnattendElement -Document $document -Parent $oobeShell -Name 'AutoLogon'
    $autoLogonPassword = Add-RelayUnattendElement -Document $document -Parent $autoLogon -Name 'Password'
    [void](Add-RelayUnattendElement -Document $document -Parent $autoLogonPassword -Name 'Value' `
        -Value (ConvertTo-RelayTestLabUnattendPassword -Password $AdministratorPassword))
    [void](Add-RelayUnattendElement -Document $document -Parent $autoLogonPassword -Name 'PlainText' -Value 'false')
    [void](Add-RelayUnattendElement -Document $document -Parent $autoLogon -Name 'Enabled' -Value 'true')
    [void](Add-RelayUnattendElement -Document $document -Parent $autoLogon -Name 'LogonCount' -Value '1')
    [void](Add-RelayUnattendElement -Document $document -Parent $autoLogon -Name 'Username' -Value 'RelayLabAdmin')
    [void](Add-RelayUnattendElement -Document $document -Parent $autoLogon -Name 'Domain' -Value '.')

    $memory = [IO.MemoryStream]::new()
    $writer = $null
    try {
        $writerSettings = [Xml.XmlWriterSettings]::new()
        $writerSettings.Encoding = [Text.UTF8Encoding]::new($false)
        $writerSettings.Indent = $true
        $writerSettings.CloseOutput = $false
        $writer = [Xml.XmlWriter]::Create($memory, $writerSettings)
        $document.Save($writer)
        $writer.Flush()
        $xml = [Text.UTF8Encoding]::new($false, $true).GetString($memory.ToArray())
    }
    finally {
        if ($writer) { $writer.Dispose() }
        $memory.Dispose()
    }

    $verified = [xml]::new()
    $verified.XmlResolver = $null
    $verified.LoadXml($xml)
    if ($xml.Contains($AdministratorPassword) -or $xml.Contains($RunnerPassword) -or
        @($verified.SelectNodes('//*[local-name()="PlainText" and text()="true"]')).Count -gt 0 -or
        @($verified.SelectNodes('//*[local-name()="LocalAccount"]')).Count -ne 2) {
        throw 'Generated answer-file XML failed its secret and account-shape checks.'
    }
    return $xml
}

function Assert-RelayTestLabCredentialDirectory {
    param([Parameter(Mandatory = $true)][string]$Path)
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Credential storage must be a regular, non-reparse directory.'
    }
    $acl = Get-Acl -LiteralPath $item.FullName -ErrorAction Stop
    if (-not $acl.AreAccessRulesProtected) {
        throw 'Credential storage must have protected, non-inherited ACLs.'
    }
    $broadAccessSids = @('S-1-1-0', 'S-1-5-11', 'S-1-5-32-545', 'S-1-5-4')
    foreach ($rule in $acl.Access) {
        if ($rule.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow) {
            $sid = $rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
            if ($sid -in $broadAccessSids) {
                throw 'Credential storage grants access to a broad local-user group.'
            }
        }
    }
}

function Protect-RelayTestLabOwnerRights {
    param([Parameter(Mandatory = $true)][string]$Path)
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Credential data must be a regular, non-reparse file.'
    }
    $acl = Get-Acl -LiteralPath $item.FullName -ErrorAction Stop
    $ownerRightsSid = [Security.Principal.SecurityIdentifier]::new('S-1-3-4')
    $existingRule = @($acl.Access | Where-Object {
        $_.AccessControlType -eq [Security.AccessControl.AccessControlType]::Deny -and
        $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -eq $ownerRightsSid.Value -and
        (($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::ChangePermissions) -ne 0) -and
        (($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::TakeOwnership) -ne 0)
    })
    if ($existingRule.Count -eq 0) {
        $denyOwnerAclChange = [Security.AccessControl.FileSystemAccessRule]::new(
            $ownerRightsSid,
            ([Security.AccessControl.FileSystemRights]::ChangePermissions -bor
                [Security.AccessControl.FileSystemRights]::TakeOwnership),
            [Security.AccessControl.AccessControlType]::Deny)
        $acl.AddAccessRule($denyOwnerAclChange)
        Set-Acl -LiteralPath $item.FullName -AclObject $acl -ErrorAction Stop
    }
    $verifiedAcl = Get-Acl -LiteralPath $item.FullName -ErrorAction Stop
    $verifiedRule = @($verifiedAcl.Access | Where-Object {
        $_.AccessControlType -eq [Security.AccessControl.AccessControlType]::Deny -and
        $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -eq $ownerRightsSid.Value -and
        (($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::ChangePermissions) -ne 0) -and
        (($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::TakeOwnership) -ne 0)
    })
    if ($verifiedRule.Count -eq 0) {
        throw 'Credential file ACL does not prevent its owner from weakening access controls.'
    }
}

function Protect-RelayTestLabCredential {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][System.Management.Automation.PSCredential]$Credential,
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][ValidateSet('Session', 'Runner')][string]$Role,
        [Parameter()][switch]$Overwrite
    )

    if ($Credential.Password.Length -eq 0) { throw 'A nonempty PowerShell Direct credential is required.' }
    Add-Type -AssemblyName System.Security -ErrorAction Stop
    $target = [IO.Path]::GetFullPath($Path)
    $directory = Split-Path -Parent $target
    if (-not (Test-Path -LiteralPath $directory -PathType Container)) {
        throw 'Credential destination directory must already exist and have protected ACLs.'
    }
    Assert-RelayTestLabCredentialDirectory -Path $directory
    if (Test-Path -LiteralPath $target) {
        $existing = Get-Item -LiteralPath $target -Force -ErrorAction Stop
        if ($existing.PSIsContainer -or ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Refusing to overwrite an unsafe credential destination.'
        }
    }
    if ((Test-Path -LiteralPath $target -PathType Leaf) -and -not $Overwrite) {
        throw "Refusing to overwrite an existing protected credential file: '$target'."
    }

    $usernameBytes = [Text.Encoding]::Unicode.GetBytes($Credential.UserName)
    $passwordCharacters = New-Object char[] $Credential.Password.Length
    $passwordBytes = $null
    $passwordPointer = [IntPtr]::Zero
    $payload = $null
    $encrypted = $null
    $entropy = [Text.Encoding]::UTF8.GetBytes("Relay.TestLab.PowerShellDirect.v1.$Role")
    $stream = $null
    $writer = $null
    $temporaryPath = $target + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    $backupPath = $target + '.' + [Guid]::NewGuid().ToString('N') + '.bak'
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
            $payload, $entropy, [Security.Cryptography.DataProtectionScope]::LocalMachine)
        [IO.File]::WriteAllBytes($temporaryPath, $encrypted)
        Protect-RelayTestLabOwnerRights -Path $temporaryPath
        if ($Overwrite -and (Test-Path -LiteralPath $target -PathType Leaf)) {
            [IO.File]::Replace($temporaryPath, $target, $backupPath, $true)
            [IO.File]::Delete($backupPath)
        }
        else {
            [IO.File]::Move($temporaryPath, $target)
        }
    }
    finally {
        if ($writer) { $writer.Dispose() }
        if ($stream) { $stream.Dispose() }
        if ($passwordPointer -ne [IntPtr]::Zero) {
            [Runtime.InteropServices.Marshal]::ZeroFreeGlobalAllocUnicode($passwordPointer)
        }
        foreach ($buffer in @($usernameBytes, $passwordCharacters, $passwordBytes, $payload, $encrypted, $entropy)) {
            if ($null -ne $buffer) { [Array]::Clear($buffer, 0, $buffer.Length) }
        }
        if (Test-Path -LiteralPath $temporaryPath -PathType Leaf) {
            [IO.File]::Delete($temporaryPath)
        }
        if (Test-Path -LiteralPath $backupPath -PathType Leaf) {
            [IO.File]::Delete($backupPath)
        }
    }
}

function Unprotect-RelayTestLabCredential {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][ValidateSet('Session', 'Runner')][string]$Role
    )

    Add-Type -AssemblyName System.Security -ErrorAction Stop
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $item.Length -gt 16KB) {
        throw 'Protected credential file is unsafe or oversized.'
    }
    Assert-RelayTestLabCredentialDirectory -Path $item.DirectoryName
    $ciphertext = [IO.File]::ReadAllBytes($Path)
    $entropy = [Text.Encoding]::UTF8.GetBytes("Relay.TestLab.PowerShellDirect.v1.$Role")
    $plaintext = $null
    $stream = $null
    $reader = $null
    $password = $null
    $usernameBytes = $null
    $passwordBytes = $null
    $passwordCharacters = $null
    try {
        $plaintext = [Security.Cryptography.ProtectedData]::Unprotect(
            $ciphertext, $entropy, [Security.Cryptography.DataProtectionScope]::LocalMachine)
        $stream = [IO.MemoryStream]::new($plaintext, $false)
        $reader = [IO.BinaryReader]::new($stream, [Text.Encoding]::Unicode, $true)
        if ($reader.ReadInt32() -ne 1) { throw 'Unsupported encrypted credential format.' }
        $usernameByteCount = $reader.ReadInt32()
        if ($usernameByteCount -lt 2 -or $usernameByteCount -gt 4096 -or ($usernameByteCount % 2) -ne 0) {
            throw 'Encrypted credential username length is invalid.'
        }
        $usernameBytes = $reader.ReadBytes($usernameByteCount)
        if ($usernameBytes.Length -ne $usernameByteCount) { throw 'Encrypted credential is truncated.' }
        $username = [Text.Encoding]::Unicode.GetString($usernameBytes)
        $passwordCharacterCount = $reader.ReadInt32()
        if ($passwordCharacterCount -lt 1 -or $passwordCharacterCount -gt 2048) {
            throw 'Encrypted credential password length is invalid.'
        }
        $passwordBytes = $reader.ReadBytes($passwordCharacterCount * 2)
        if ($passwordBytes.Length -ne ($passwordCharacterCount * 2) -or $stream.Position -ne $stream.Length) {
            throw 'Encrypted credential payload is truncated or contains trailing data.'
        }
        $passwordCharacters = [Text.Encoding]::Unicode.GetChars($passwordBytes)
        $password = [Security.SecureString]::new()
        foreach ($character in $passwordCharacters) { $password.AppendChar($character) }
        $password.MakeReadOnly()
        $credential = [System.Management.Automation.PSCredential]::new($username, $password)
        $password = $null
        return $credential
    }
    finally {
        if ($password) { $password.Dispose() }
        if ($reader) { $reader.Dispose() }
        if ($stream) { $stream.Dispose() }
        foreach ($buffer in @($ciphertext, $entropy, $plaintext, $usernameBytes, $passwordBytes, $passwordCharacters)) {
            if ($null -ne $buffer) { [Array]::Clear($buffer, 0, $buffer.Length) }
        }
    }
}

function Get-RelayTestLabLsaSecretInteropSource {
    [CmdletBinding()]
    param()

    @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;

public static class RelayTestLabLsaSecret
{
    private const uint PolicyCreateSecret = 0x20;
    private const uint StatusSuccess = 0;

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

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern uint LsaOpenPolicy(
        IntPtr systemName, ref LsaObjectAttributes attributes, uint desiredAccess, out IntPtr policyHandle);

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern uint LsaStorePrivateData(
        IntPtr policyHandle, ref LsaUnicodeString keyName, ref LsaUnicodeString privateData);

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern uint LsaClose(IntPtr policyHandle);

    [DllImport("advapi32.dll")]
    private static extern uint LsaNtStatusToWinError(uint status);

    public static void StoreDefaultPassword(SecureString password)
    {
        if (password == null || password.Length == 0)
            throw new ArgumentException("A nonempty password is required.", "password");
        Store(password);
    }

    public static void DeleteDefaultPassword()
    {
        Store(null);
    }

    private static void Store(SecureString password)
    {
        IntPtr policyHandle = IntPtr.Zero;
        IntPtr keyBuffer = IntPtr.Zero;
        IntPtr passwordBuffer = IntPtr.Zero;
        try
        {
            var attributes = new LsaObjectAttributes();
            attributes.Length = (uint)Marshal.SizeOf(typeof(LsaObjectAttributes));
            uint status = LsaOpenPolicy(IntPtr.Zero, ref attributes, PolicyCreateSecret, out policyHandle);
            ThrowOnFailure(status, "LsaOpenPolicy");

            const string key = "DefaultPassword";
            keyBuffer = Marshal.StringToHGlobalUni(key);
            var keyName = new LsaUnicodeString();
            keyName.Length = checked((ushort)(key.Length * 2));
            keyName.MaximumLength = checked((ushort)(keyName.Length + 2));
            keyName.Buffer = keyBuffer;

            var secret = new LsaUnicodeString();
            if (password != null)
            {
                passwordBuffer = Marshal.SecureStringToGlobalAllocUnicode(password);
                secret.Length = checked((ushort)(password.Length * 2));
                secret.MaximumLength = checked((ushort)(secret.Length + 2));
                secret.Buffer = passwordBuffer;
            }
            status = LsaStorePrivateData(policyHandle, ref keyName, ref secret);
            ThrowOnFailure(status, "LsaStorePrivateData");
        }
        finally
        {
            if (passwordBuffer != IntPtr.Zero)
                Marshal.ZeroFreeGlobalAllocUnicode(passwordBuffer);
            if (keyBuffer != IntPtr.Zero)
                Marshal.FreeHGlobal(keyBuffer);
            if (policyHandle != IntPtr.Zero)
                LsaClose(policyHandle);
        }
    }

    private static void ThrowOnFailure(uint status, string operation)
    {
        if (status == StatusSuccess) return;
        uint error = LsaNtStatusToWinError(status);
        throw new Win32Exception((int)error, operation + " failed.");
    }
}
'@
}

function Get-RelayTestLabIsoWriterSource {
    [CmdletBinding()]
    param()

    @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

public static class RelayTestLabIsoWriter
{
    public static void WriteImageStream(object imageStream, string isoPath)
    {
        if (imageStream == null) throw new ArgumentNullException("imageStream");
        if (String.IsNullOrWhiteSpace(isoPath))
            throw new ArgumentException("An ISO destination is required.", "isoPath");

        IStream source = null;
        try
        {
            source = (IStream)imageStream;
            using (FileStream output = new FileStream(isoPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                IStream destination = new FileStreamComIStream(output);
                source.CopyTo(destination, Int64.MaxValue, IntPtr.Zero, IntPtr.Zero);
                destination.Commit(0);
                output.Flush(true);
            }
        }
        finally
        {
            if (source != null && Marshal.IsComObject(source)) Marshal.ReleaseComObject(source);
        }
    }

    private sealed class FileStreamComIStream : IStream
    {
        private readonly Stream stream;

        public FileStreamComIStream(Stream stream) { this.stream = stream; }

        public void Read(byte[] buffer, int count, IntPtr bytesRead)
        {
            int read = stream.Read(buffer, 0, count);
            if (bytesRead != IntPtr.Zero) Marshal.WriteInt32(bytesRead, read);
        }

        public void Write(byte[] buffer, int count, IntPtr bytesWritten)
        {
            stream.Write(buffer, 0, count);
            if (bytesWritten != IntPtr.Zero) Marshal.WriteInt32(bytesWritten, count);
        }

        public void Seek(long offset, int origin, IntPtr newPosition)
        {
            long position = stream.Seek(offset, (SeekOrigin)origin);
            if (newPosition != IntPtr.Zero) Marshal.WriteInt64(newPosition, position);
        }

        public void SetSize(long size) { stream.SetLength(size); }

        public void CopyTo(IStream destination, long count, IntPtr bytesRead, IntPtr bytesWritten)
        {
            byte[] buffer = new byte[65536];
            long totalRead = 0;
            long totalWritten = 0;
            while (totalRead < count)
            {
                int wanted = (int)Math.Min(buffer.Length, count - totalRead);
                int read = stream.Read(buffer, 0, wanted);
                if (read == 0) break;
                IntPtr writtenPointer = Marshal.AllocHGlobal(sizeof(int));
                try
                {
                    destination.Write(buffer, read, writtenPointer);
                    int written = Marshal.ReadInt32(writtenPointer);
                    totalRead += read;
                    totalWritten += written;
                    if (written != read) throw new IOException("Short write while creating the unattended ISO.");
                }
                finally { Marshal.FreeHGlobal(writtenPointer); }
            }
            if (bytesRead != IntPtr.Zero) Marshal.WriteInt64(bytesRead, totalRead);
            if (bytesWritten != IntPtr.Zero) Marshal.WriteInt64(bytesWritten, totalWritten);
        }

        public void Commit(int flags) { stream.Flush(); }
        public void Revert() { throw new NotSupportedException(); }
        public void LockRegion(long offset, long count, int lockType) { throw new NotSupportedException(); }
        public void UnlockRegion(long offset, long count, int lockType) { throw new NotSupportedException(); }

        public void Stat(out System.Runtime.InteropServices.ComTypes.STATSTG stat, int flags)
        {
            stat = new System.Runtime.InteropServices.ComTypes.STATSTG();
            stat.type = 2;
            stat.cbSize = stream.Length;
        }

        public void Clone(out IStream clone) { clone = null; throw new NotSupportedException(); }
    }
}
'@
}

function New-RelayTestLabUnattendIso {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][ValidateNotNullOrEmpty()][string]$XmlPath,
        [Parameter(Mandatory = $true)][ValidateNotNullOrEmpty()][string]$IsoPath
    )

    $xmlFile = Get-Item -LiteralPath $XmlPath -Force -ErrorAction Stop
    if ($xmlFile.PSIsContainer -or ($xmlFile.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The unattended XML source must be a regular, non-reparse file.'
    }
    if (Test-Path -LiteralPath $IsoPath) {
        throw 'The answer ISO destination already exists; refusing to overwrite it.'
    }
    if (-not ('RelayTestLabIsoWriter' -as [type])) {
        Add-Type -TypeDefinition (Get-RelayTestLabIsoWriterSource) -Language CSharp -ErrorAction Stop | Out-Null
    }

    $filesystemImage = $null
    $resultImage = $null
    $stagingRoot = Join-Path (Split-Path -Parent ([IO.Path]::GetFullPath($IsoPath))) `
        ('.relay-unattend-' + [Guid]::NewGuid().ToString('N'))
    try {
        [IO.Directory]::CreateDirectory($stagingRoot) | Out-Null
        [IO.File]::Copy($xmlFile.FullName, (Join-Path $stagingRoot 'Autounattend.xml'), $false)
        $filesystemImage = New-Object -ComObject IMAPI2FS.MsftFileSystemImage -ErrorAction Stop
        $filesystemImage.FileSystemsToCreate = 3
        $filesystemImage.VolumeName = 'RELAYUNATTEND'
        $filesystemImage.Root.AddTree($stagingRoot, $false)
        $resultImage = $filesystemImage.CreateResultImage()
        [RelayTestLabIsoWriter]::WriteImageStream($resultImage.ImageStream, [IO.Path]::GetFullPath($IsoPath))
        $iso = Get-Item -LiteralPath $IsoPath -Force -ErrorAction Stop
        if ($iso.PSIsContainer -or $iso.Length -lt 34816 -or
            ($iso.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The unattended ISO output failed its file-size and type checks.'
        }
        $signature = New-Object byte[] 5
        $stream = [IO.File]::OpenRead($iso.FullName)
        try {
            [void]$stream.Seek(32769, [IO.SeekOrigin]::Begin)
            if ($stream.Read($signature, 0, $signature.Length) -ne $signature.Length -or
                [Text.Encoding]::ASCII.GetString($signature) -cne 'CD001') {
                throw 'The unattended ISO output is missing its ISO-9660 volume descriptor.'
            }
        }
        finally {
            $stream.Dispose()
            [Array]::Clear($signature, 0, $signature.Length)
        }
        return $iso.FullName
    }
    catch {
        if (Test-Path -LiteralPath $IsoPath -PathType Leaf) {
            [IO.File]::Delete([IO.Path]::GetFullPath($IsoPath))
        }
        throw
    }
    finally {
        if ($resultImage -and [Runtime.InteropServices.Marshal]::IsComObject($resultImage)) {
            [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($resultImage)
        }
        if ($filesystemImage -and [Runtime.InteropServices.Marshal]::IsComObject($filesystemImage)) {
            [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($filesystemImage)
        }
        if (Test-Path -LiteralPath $stagingRoot -PathType Container) {
            Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction Stop
        }
    }
}

Export-ModuleMember -Function @(
    'New-RelayTestLabPassword',
    'ConvertTo-RelayTestLabUnattendPassword',
    'New-RelayTestLabUnattendXml',
    'Protect-RelayTestLabCredential',
    'Unprotect-RelayTestLabCredential',
    'Get-RelayTestLabLsaSecretInteropSource',
    'Get-RelayTestLabIsoWriterSource',
    'New-RelayTestLabUnattendIso'
)
