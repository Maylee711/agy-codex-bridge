param([ValidatePattern('^[0-9a-f]{8}$')][string]$Job,[ValidatePattern('^[a-z_]+$')][string]$State)
$ErrorActionPreference='Stop'
# Do not show project names, prompts or output on the lock screen.
$body="Job $Job - $State"
try {
  [void][Windows.UI.Notifications.ToastNotificationManager,Windows.UI.Notifications,ContentType=WindowsRuntime]
  [void][Windows.Data.Xml.Dom.XmlDocument,Windows.Data.Xml.Dom.XmlDocument,ContentType=WindowsRuntime]
  $doc=[Windows.Data.Xml.Dom.XmlDocument]::new()
  $doc.LoadXml("<toast><visual><binding template='ToastGeneric'><text>Codex / Antigravity Bridge</text><text>$body</text></binding></visual></toast>")
  $toast=[Windows.UI.Notifications.ToastNotification]::new($doc)
  $app='Microsoft.Windows.PowerShell'
  $notifier=[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($app)
  if($notifier.Setting -ne 'Enabled'){throw 'TOAST_DISABLED'}
  $notifier.Show($toast)
} catch {
  Add-Type -AssemblyName System.Windows.Forms
  Add-Type -AssemblyName System.Drawing
  $icon=New-Object System.Windows.Forms.NotifyIcon
  try {
    $icon.Icon=[System.Drawing.SystemIcons]::Information
    $icon.Visible=$true
    $icon.ShowBalloonTip(3000,"Codex / Antigravity Bridge",$body,[System.Windows.Forms.ToolTipIcon]::Info)
    Start-Sleep -Seconds 4
  }finally{$icon.Dispose()}
}
