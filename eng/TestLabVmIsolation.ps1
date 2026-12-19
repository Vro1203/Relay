#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [Guid]$VmId
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$targetVms = @(Get-VM -Id $VmId -ErrorAction Stop)
if ($targetVms.Count -ne 1 -or $targetVms[0].Id -ne $VmId -or
    $targetVms[0].Name -cne 'RELAY TEST LAB' -or $targetVms[0].Generation -ne 2) {
    throw 'The exact existing Generation 2 RELAY TEST LAB VM was not found.'
}
$vm = $targetVms[0]
$adapters = @(Get-VMNetworkAdapter -VM $vm -ErrorAction Stop)
if (@($adapters | Where-Object { -not [string]::IsNullOrWhiteSpace($_.SwitchName) }).Count -ne 0) {
    throw 'The Test Lab VM has a connected network adapter.'
}
$drives = @(Get-VMHardDiskDrive -VM $vm -ErrorAction Stop)
if ($drives.Count -eq 0) {
    throw 'The Test Lab VM has no disposable virtual disk.'
}
if (-not (Get-Command Get-DiskImage -ErrorAction SilentlyContinue)) {
    throw 'Get-DiskImage is unavailable; host attachment of Test Lab disks cannot be ruled out.'
}

$targetChain = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($drive in $drives) {
    if ([string]::IsNullOrWhiteSpace($drive.Path) -or
        $drive.Path -match '^(?i)\\\\\.\\PhysicalDrive' -or
        [IO.Path]::GetExtension($drive.Path) -ieq '.vhds') {
        throw "The Test Lab VM uses a physical or shared disk: '$($drive.Path)'."
    }
    $diskPath = [IO.Path]::GetFullPath($drive.Path)
    for ($depth = 0; $depth -lt 32; $depth++) {
        if ([IO.Path]::GetExtension($diskPath) -notin @('.vhd', '.vhdx', '.avhdx')) {
            throw "Unsupported virtual disk in Test Lab chain: '$diskPath'."
        }
        if (-not $targetChain.Add($diskPath)) {
            throw "The Test Lab VM has a shared or cyclic virtual disk chain at '$diskPath'."
        }
        $hostImage = Get-DiskImage -ImagePath $diskPath -ErrorAction Stop
        if ($hostImage -and $hostImage.Attached) {
            throw "Test Lab disk '$diskPath' is also attached to the host."
        }
        $vhd = Get-VHD -Path $diskPath -ErrorAction Stop
        if ([string]::IsNullOrWhiteSpace($vhd.ParentPath)) { break }
        $diskPath = [IO.Path]::GetFullPath($vhd.ParentPath)
    }
    if ($depth -eq 32) { throw "Test Lab disk chain exceeds the inspection limit: '$($drive.Path)'." }
}

foreach ($otherVm in @(Get-VM -ErrorAction Stop | Where-Object { $_.Id -ne $vm.Id })) {
    foreach ($otherDrive in @(Get-VMHardDiskDrive -VM $otherVm -ErrorAction Stop)) {
        if ([string]::IsNullOrWhiteSpace($otherDrive.Path) -or
            [IO.Path]::GetExtension($otherDrive.Path) -notin @('.vhd', '.vhdx', '.avhdx')) {
            throw "Cannot verify virtual-disk isolation from VM '$($otherVm.Name)'."
        }
        $diskPath = [IO.Path]::GetFullPath($otherDrive.Path)
        for ($depth = 0; $depth -lt 32; $depth++) {
            if ($targetChain.Contains($diskPath)) {
                throw "Test Lab disk '$diskPath' is also attached to VM '$($otherVm.Name)'."
            }
            $vhd = Get-VHD -Path $diskPath -ErrorAction Stop
            if ([string]::IsNullOrWhiteSpace($vhd.ParentPath)) { break }
            $diskPath = [IO.Path]::GetFullPath($vhd.ParentPath)
        }
        if ($depth -eq 32) { throw "Another VM's disk chain exceeds the inspection limit: '$($otherDrive.Path)'." }
    }
}

$dvdDrives = @(Get-VMDvdDrive -VM $vm -ErrorAction Stop |
    Where-Object { -not [string]::IsNullOrWhiteSpace($_.Path) })
if ($dvdDrives.Count -gt 0) {
    throw 'The Test Lab VM has host-backed DVD/ISO media attached.'
}

return $vm
