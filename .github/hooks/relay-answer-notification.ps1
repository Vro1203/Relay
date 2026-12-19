$ErrorActionPreference = 'Stop'
$logPath = Join-Path $PSScriptRoot 'relay-answer-notification.log'
function Write-HookLog([string]$Message) {
    $line = '{0} {1}{2}' -f [DateTimeOffset]::UtcNow.ToString('O'), $Message, [Environment]::NewLine
    [IO.File]::AppendAllText($logPath, $line, [Text.UTF8Encoding]::new($false))
}

# Slack is sent only by NASLUCH.
try {
    Write-HookLog ("started cwd={0} session={1} interactive={2}" -f
        (Get-Location).Path, [Diagnostics.Process]::GetCurrentProcess().SessionId, [Environment]::UserInteractive)
    $null = [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]
    $null = [Windows.UI.Notifications.ToastNotification, Windows.UI.Notifications, ContentType = WindowsRuntime]
    $null = [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime]
    Add-Type 'using System; using System.Runtime.InteropServices; public static class RelayHookForeground { [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow(); }'

    $notifier = [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('Microsoft.VisualStudioCode')
    if ($notifier.Setting.ToString() -ne 'Enabled') {
        throw "Windows notifications for Visual Studio Code are $($notifier.Setting)."
    }

    $xml = New-Object Windows.Data.Xml.Dom.XmlDocument
    $xml.LoadXml('<toast><visual><binding template="ToastGeneric"><text/></binding></visual><audio silent="true"/></toast>')
    $xml.GetElementsByTagName('text').Item(0).InnerText = 'RELAY: Copilot zako' + [char]0x144 + 'czy' + [char]0x142 + ' odpowied' + [char]0x17A
    $toast = [Windows.UI.Notifications.ToastNotification]::new($xml)
    $toast.Tag = 'RelayCopilotStop'
    $toast.Group = 'RelayWorkspace'
    $foreground = [RelayHookForeground]::GetForegroundWindow()
    $notifier.Show($toast)
    Start-Sleep -Milliseconds 300
    $history = @([Windows.UI.Notifications.ToastNotificationManager]::History.GetHistory('Microsoft.VisualStudioCode') |
        Where-Object { $_.Tag -eq 'RelayCopilotStop' -and $_.Group -eq 'RelayWorkspace' })
    Write-HookLog ("sent result=ShowReturned history={0} foregroundUnchanged={1} exit=0" -f
        ($history.Count -gt 0), ($foreground -eq [RelayHookForeground]::GetForegroundWindow()))
    [Console]::Out.WriteLine('{}')
}
catch {
    $errorMessage = $_.Exception.Message -replace '[\r\n]+', ' '
    try {
        Write-HookLog "failed exit=1 error=$errorMessage"
    }
    catch {
        [Console]::Error.WriteLine("RELAY notification log failed: $($_.Exception.Message)")
    }
    [Console]::Error.WriteLine("RELAY notification failed: $errorMessage")
    exit 1
}
