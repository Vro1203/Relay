param(
    [Parameter(Mandatory = $true)][string]$AppA,
    [Parameter(Mandatory = $true)][string]$AppB,
    [Parameter(Mandatory = $true)][string]$SyntheticDataRoot,
    [Parameter(Mandatory = $true)][string]$AuditRoot,
    [int]$WarmupSeconds = 20,
    [int]$MeasureSeconds = 30
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
public static class RelayBlurAuditNative {
 [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] public struct STARTUPINFO { public int cb; public string lpReserved; public string lpDesktop; public string lpTitle; public int dwX,dwY,dwXSize,dwYSize,dwXCountChars,dwYCountChars,dwFillAttribute,dwFlags; public short wShowWindow,cbReserved2; public IntPtr lpReserved2,hStdInput,hStdOutput,hStdError; }
 [StructLayout(LayoutKind.Sequential)] public struct PROCESS_INFORMATION { public IntPtr hProcess,hThread; public uint dwProcessId,dwThreadId; }
 [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left,Top,Right,Bottom; }
 public delegate bool EnumProc(IntPtr window, IntPtr parameter);
 [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)] public static extern IntPtr CreateDesktop(string name,IntPtr device,IntPtr devmode,uint flags,uint access,IntPtr security);
 [DllImport("user32.dll",SetLastError=true)] public static extern bool CloseDesktop(IntPtr desktop);
 [DllImport("user32.dll",SetLastError=true)] public static extern IntPtr OpenInputDesktop(uint flags,bool inherit,uint access);
 [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)] public static extern bool GetUserObjectInformation(IntPtr handle,int index,StringBuilder buffer,int length,out int needed);
 [DllImport("user32.dll",SetLastError=true)] public static extern bool EnumDesktopWindows(IntPtr desktop,EnumProc callback,IntPtr parameter);
 [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window,out uint processId);
 [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr window,StringBuilder text,int max);
 [DllImport("user32.dll",SetLastError=true)] public static extern bool GetWindowRect(IntPtr window,out RECT rect);
 [DllImport("user32.dll",SetLastError=true)] public static extern bool PrintWindow(IntPtr window,IntPtr dc,uint flags);
 [DllImport("user32.dll",SetLastError=true)] public static extern bool PostMessage(IntPtr window,uint message,IntPtr wparam,IntPtr lparam);
 [DllImport("user32.dll",SetLastError=true)] public static extern bool SetWindowPos(IntPtr window,IntPtr after,int x,int y,int width,int height,uint flags);
 [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] public static extern bool CreateProcess(string app,StringBuilder cmd,IntPtr pa,IntPtr ta,bool inherit,uint flags,IntPtr env,string cwd,ref STARTUPINFO startup,out PROCESS_INFORMATION info);
 [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
 public static string DesktopName(IntPtr handle) { var b=new StringBuilder(512);int needed;if(!GetUserObjectInformation(handle,2,b,b.Capacity*2,out needed)) throw new Win32Exception(Marshal.GetLastWin32Error());return b.ToString(); }
 public static IntPtr FindWindow(IntPtr desktop,uint pid) { var found=IntPtr.Zero; EnumProc callback=(h,l)=>{uint p;GetWindowThreadProcessId(h,out p);if(p==pid && IsWindowVisible(h)) found=h;return true;}; bool ok=EnumDesktopWindows(desktop,callback,IntPtr.Zero);GC.KeepAlive(callback);if(!ok){int e=Marshal.GetLastWin32Error();if(e==0 || e==203)return IntPtr.Zero;throw new Win32Exception(e);}return found; }
 public static string Title(IntPtr window) { var b=new StringBuilder(512);GetWindowText(window,b,b.Capacity);return b.ToString(); }
}
'@

function Capture-Window {
    param([IntPtr]$Window, [string]$Path)
    $rect = New-Object 'RelayBlurAuditNative+RECT'
    if (-not [RelayBlurAuditNative]::GetWindowRect($Window, [ref]$rect)) {
        throw 'GetWindowRect failed.'
    }
    $width = $rect.Right - $rect.Left
    $height = $rect.Bottom - $rect.Top
    if ($width -ne 1280 -or $height -ne 800) {
        throw "Unexpected window size: ${width}x${height}."
    }
    $bitmap = New-Object Drawing.Bitmap($width, $height)
    try {
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $dc = $graphics.GetHdc()
            try {
                if (-not [RelayBlurAuditNative]::PrintWindow($Window, $dc, 2)) {
                    throw 'PrintWindow failed.'
                }
            } finally {
                $graphics.ReleaseHdc($dc)
            }
        } finally {
            $graphics.Dispose()
        }
        $bitmap.Save($Path, [Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $bitmap.Dispose()
    }
}

function Get-MotionDifference {
    param([string]$FirstPath, [string]$SecondPath)
    $first = [Drawing.Bitmap]::FromFile($FirstPath)
    $second = [Drawing.Bitmap]::FromFile($SecondPath)
    try {
        $changed = 0
        $sampled = 0
        for ($y = 24; $y -lt 800; $y += 8) {
            for ($x = 24; $x -lt 1280; $x += 8) {
                $a = $first.GetPixel($x, $y)
                $b = $second.GetPixel($x, $y)
                if ([Math]::Abs($a.R - $b.R) + [Math]::Abs($a.G - $b.G) +
                    [Math]::Abs($a.B - $b.B) -gt 18) {
                    $changed++
                }
                $sampled++
            }
        }
        return [Math]::Round(100.0 * $changed / $sampled, 2)
    } finally {
        $first.Dispose()
        $second.Dispose()
    }
}

function Invoke-Variant {
    param([string]$Variant, [string]$AppPath, [int]$Index)
    $runRoot = Join-Path $AuditRoot ('run-' + $Index)
    $dataRoot = Join-Path $runRoot 'data'
    $processRoot = Join-Path $runRoot 'process'
    New-Item -ItemType Directory -Path $dataRoot,$processRoot -Force | Out-Null
    Get-ChildItem -LiteralPath $SyntheticDataRoot -Force | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $dataRoot -Recurse -Force
    }
    foreach ($directory in @('APPDATA','LOCALAPPDATA','TEMP')) {
        $path = Join-Path $processRoot $directory
        New-Item -ItemType Directory -Path $path -Force | Out-Null
    }

    $savedEnvironment = @{}
    foreach ($name in @('APPDATA','LOCALAPPDATA','TEMP','TMP','RELAY_TEST_DATA_ROOT')) {
        $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    }
    [Environment]::SetEnvironmentVariable('APPDATA', (Join-Path $processRoot 'APPDATA'), 'Process')
    [Environment]::SetEnvironmentVariable('LOCALAPPDATA', (Join-Path $processRoot 'LOCALAPPDATA'), 'Process')
    [Environment]::SetEnvironmentVariable('TEMP', (Join-Path $processRoot 'TEMP'), 'Process')
    [Environment]::SetEnvironmentVariable('TMP', (Join-Path $processRoot 'TEMP'), 'Process')
    [Environment]::SetEnvironmentVariable('RELAY_TEST_DATA_ROOT', $dataRoot, 'Process')

    $desktopName = 'RelayBlurAudit-' + [Guid]::NewGuid().ToString('N')
    $desktop = [RelayBlurAuditNative]::CreateDesktop($desktopName,[IntPtr]::Zero,[IntPtr]::Zero,0,0x01ff,[IntPtr]::Zero)
    if ($desktop -eq [IntPtr]::Zero) {
        foreach ($name in $savedEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($name,$savedEnvironment[$name],'Process')
        }
        throw "CreateDesktop failed $([Runtime.InteropServices.Marshal]::GetLastWin32Error())."
    }
    $inputDesktop = [RelayBlurAuditNative]::OpenInputDesktop(0,$false,0x0001)
    if ($inputDesktop -eq [IntPtr]::Zero) {
        [void][RelayBlurAuditNative]::CloseDesktop($desktop)
        foreach ($name in $savedEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($name,$savedEnvironment[$name],'Process')
        }
        throw 'Cannot read active desktop; refusing test.'
    }
    $process = $null
    $mainWindow = [IntPtr]::Zero
    $failureLog = Join-Path $AuditRoot 'cpu-failures.log'
    $cleanupLog = Join-Path $AuditRoot 'cpu-cleanup.log'
    try {
        $activeName = [RelayBlurAuditNative]::DesktopName($inputDesktop)
        $hiddenName = [RelayBlurAuditNative]::DesktopName($desktop)
        if ($activeName -eq $hiddenName) {
            throw 'Test desktop unexpectedly active.'
        }
        $startup = New-Object 'RelayBlurAuditNative+STARTUPINFO'
        $startup.cb = [Runtime.InteropServices.Marshal]::SizeOf($startup)
        $startup.lpDesktop = 'WinSta0\' + $desktopName
        $info = New-Object 'RelayBlurAuditNative+PROCESS_INFORMATION'
        $command = New-Object Text.StringBuilder(('"' + $AppPath + '"'))
        if (-not [RelayBlurAuditNative]::CreateProcess(
                $AppPath,$command,[IntPtr]::Zero,[IntPtr]::Zero,$false,0,[IntPtr]::Zero,
                (Split-Path $AppPath),[ref]$startup,[ref]$info)) {
            throw "CreateProcess failed $([Runtime.InteropServices.Marshal]::GetLastWin32Error())."
        }
        [void][RelayBlurAuditNative]::CloseHandle($info.hThread)
        [void][RelayBlurAuditNative]::CloseHandle($info.hProcess)
        $process = Get-Process -Id $info.dwProcessId
        $process.PriorityClass = 'BelowNormal'
        $windowDeadline = [Diagnostics.Stopwatch]::StartNew()
        do {
            Start-Sleep -Milliseconds 250
            $process.Refresh()
            if ($process.HasExited) {
                throw "Relay $Variant exited before creating its window: $($process.ExitCode)."
            }
            $mainWindow = [RelayBlurAuditNative]::FindWindow($desktop,$info.dwProcessId)
            if ($mainWindow -ne [IntPtr]::Zero -and
                [RelayBlurAuditNative]::Title($mainWindow) -ne 'Relay') {
                $mainWindow = [IntPtr]::Zero
            }
        } while ($mainWindow -eq [IntPtr]::Zero -and $windowDeadline.Elapsed.TotalSeconds -lt 60)
        if ($mainWindow -eq [IntPtr]::Zero) {
            throw "Relay $Variant did not create its main window on the inactive desktop."
        }

        if (-not [RelayBlurAuditNative]::SetWindowPos(
                $mainWindow,[IntPtr]::Zero,0,0,1280,800,0x0016)) {
            throw 'Could not set the diagnostic window to 1280x800.'
        }
        $automationWindow = [Windows.Automation.AutomationElement]::FromHandle($mainWindow)
        if (-not $automationWindow) {
            throw 'UI Automation could not access the inactive-desktop window.'
        }
        $fixtureButton = New-Object Windows.Automation.PropertyCondition(
            [Windows.Automation.AutomationElement]::NameProperty,
            'Opcje gry: Synthetic performance fixture')
        if (-not $automationWindow.FindFirst(
                [Windows.Automation.TreeScope]::Descendants,$fixtureButton)) {
            throw 'The synthetic base-library fixture was not visible.'
        }
        Start-Sleep -Seconds $WarmupSeconds
        $dpi = [RelayBlurAuditNative]::GetDpiForWindow($mainWindow)
        $beforePath = Join-Path $AuditRoot ("run-{0}-{1}-before.png" -f $Index,$Variant)
        $afterPath = Join-Path $AuditRoot ("run-{0}-{1}-after.png" -f $Index,$Variant)
        Capture-Window $mainWindow $beforePath
        Start-Sleep -Seconds 5
        Capture-Window $mainWindow $afterPath
        $motionDifference = Get-MotionDifference $beforePath $afterPath

        $process.Refresh()
        $privateBefore = $process.PrivateMemorySize64
        $workingSetBefore = $process.WorkingSet64
        $cpuBefore = $process.TotalProcessorTime.TotalSeconds
        $timer = [Diagnostics.Stopwatch]::StartNew()
        Start-Sleep -Seconds $MeasureSeconds
        $timer.Stop()
        $process.Refresh()
        $cpuAfter = $process.TotalProcessorTime.TotalSeconds
        $privateAfter = $process.PrivateMemorySize64
        $workingSetAfter = $process.WorkingSet64
        $inputNow = [RelayBlurAuditNative]::OpenInputDesktop(0,$false,0x0001)
        try {
            if ([RelayBlurAuditNative]::DesktopName($inputNow) -ne $activeName) {
                throw 'The active desktop changed during measurement.'
            }
        } finally {
            [void][RelayBlurAuditNative]::CloseDesktop($inputNow)
        }

        $result = [pscustomobject]@{
            Index = $Index
            Variant = $Variant
            ProcessId = $process.Id
            AppPath = $AppPath
            WindowSize = '1280x800'
            Dpi = $dpi
            WarmupSeconds = $WarmupSeconds
            MeasureSeconds = [Math]::Round($timer.Elapsed.TotalSeconds,2)
            CpuPercentOneCore = [Math]::Round(100.0 * ($cpuAfter - $cpuBefore) / $timer.Elapsed.TotalSeconds,2)
            PrivateBytesBefore = $privateBefore
            PrivateBytesAfter = $privateAfter
            WorkingSetBytesBefore = $workingSetBefore
            WorkingSetBytesAfter = $workingSetAfter
            BackgroundPixelChangePercent = $motionDifference
            BackgroundMotionObserved = ($motionDifference -gt 0)
            BeforeScreenshot = $beforePath
            AfterScreenshot = $afterPath
        }
        Add-Content -LiteralPath (Join-Path $AuditRoot 'cpu-samples.jsonl') -Value ($result | ConvertTo-Json -Compress)
        return $result
    } catch {
        Add-Content -LiteralPath $failureLog -Value ("RUN={0} VARIANT={1} ERROR={2}" -f $Index,$Variant,$_.ToString())
        throw
    } finally {
        $cleanup = "RUN=$Index VARIANT=$Variant PROCESS_NOT_STARTED"
        if ($process -and -not $process.HasExited) {
            $cleanup = "RUN=$Index VARIANT=$Variant WM_CLOSE_SENT"
            if ($mainWindow -ne [IntPtr]::Zero) {
                [void][RelayBlurAuditNative]::PostMessage($mainWindow,0x0010,[IntPtr]::Zero,[IntPtr]::Zero)
            }
            if (-not $process.WaitForExit(15000)) {
                $cleanup = "RUN=$Index VARIANT=$Variant WM_CLOSE_TIMEOUT; FORCE_CLEANUP_PID=$($process.Id)"
                Stop-Process -Id $process.Id -Force
                $process.WaitForExit()
            } else {
                $cleanup = "RUN=$Index VARIANT=$Variant NORMAL_EXIT_AFTER_WM_CLOSE"
            }
        } elseif ($process) {
            $cleanup = "RUN=$Index VARIANT=$Variant PROCESS_ALREADY_EXITED"
        }
        Add-Content -LiteralPath $cleanupLog -Value $cleanup
        [void][RelayBlurAuditNative]::CloseDesktop($inputDesktop)
        [void][RelayBlurAuditNative]::CloseDesktop($desktop)
        foreach ($name in $savedEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($name,$savedEnvironment[$name],'Process')
        }
    }
}

$order = @(
    @{ Variant='A'; Path=$AppA },
    @{ Variant='B'; Path=$AppB },
    @{ Variant='B'; Path=$AppB },
    @{ Variant='A'; Path=$AppA },
    @{ Variant='A'; Path=$AppA },
    @{ Variant='B'; Path=$AppB }
)
$results = @()
for ($index = 0; $index -lt $order.Count; $index++) {
    $results += Invoke-Variant $order[$index].Variant $order[$index].Path ($index + 1)
}
$pairs = @()
for ($index = 0; $index -lt 3; $index++) {
    $first = $results[$index * 2]
    $second = $results[$index * 2 + 1]
    if ($first.Variant -eq 'A') { $a = $first; $b = $second } else { $b = $first; $a = $second }
    $pairs += [pscustomobject]@{
        Pair = $index + 1
        Order = $first.Variant + '/' + $second.Variant
        APercentOneCore = $a.CpuPercentOneCore
        BPercentOneCore = $b.CpuPercentOneCore
        ReductionPercentagePoints = [Math]::Round($a.CpuPercentOneCore - $b.CpuPercentOneCore,2)
    }
}
$summary = [pscustomobject]@{
    Order = 'A/B, B/A, A/B'
    Pairs = $pairs
    AStats = [pscustomobject]@{
        Minimum = ($results | Where-Object Variant -eq 'A' | Measure-Object CpuPercentOneCore -Minimum).Minimum
        Median = (($results | Where-Object Variant -eq 'A' | Select-Object -ExpandProperty CpuPercentOneCore | Sort-Object)[1])
        Maximum = ($results | Where-Object Variant -eq 'A' | Measure-Object CpuPercentOneCore -Maximum).Maximum
    }
    BStats = [pscustomobject]@{
        Minimum = ($results | Where-Object Variant -eq 'B' | Measure-Object CpuPercentOneCore -Minimum).Minimum
        Median = (($results | Where-Object Variant -eq 'B' | Select-Object -ExpandProperty CpuPercentOneCore | Sort-Object)[1])
        Maximum = ($results | Where-Object Variant -eq 'B' | Measure-Object CpuPercentOneCore -Maximum).Maximum
    }
    MedianPairReductionPercentagePoints = ($pairs | Select-Object -ExpandProperty ReductionPercentagePoints | Sort-Object)[1]
    Results = $results
}
$summary | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $AuditRoot 'cpu-summary.json') -Encoding UTF8
$summary | ConvertTo-Json -Depth 6
