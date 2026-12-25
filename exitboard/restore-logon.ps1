# Current-user logon only. No elevation, saved password or background watchdog.
param([switch]$Unregister)
$ErrorActionPreference = 'Stop'
$name = 'ExitBoard-Restore'
$python = 'D:\APP\Python\pythonw.exe'
$script = Join-Path $PSScriptRoot 'restore_exits.py'
$arguments = "-E -s -B `"$script`" --logon"
$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$existing = Get-ScheduledTask -TaskPath '\' -TaskName $name -ErrorAction SilentlyContinue
if ($existing) {
    if ($existing.Actions.Count -ne 1 -or $existing.Actions[0].Execute -ne $python -or
        $existing.Actions[0].Arguments -ne $arguments) {
        throw 'A different task already uses this name; not replacing or removing it.'
    }
    if ($Unregister) {
        $existing | Unregister-ScheduledTask -Confirm:$false
    } else {
        $existing
    }
    return
}
if ($Unregister) { return }
foreach ($file in $python, $script) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing: $file" }
}
$action = New-ScheduledTaskAction -Execute $python -Argument $arguments -WorkingDirectory $PSScriptRoot
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
# The helper bounds its own wait. Never set a job lifetime on the proxy children.
$settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -StartWhenAvailable `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero)
Register-ScheduledTask -TaskPath '\' -TaskName $name -Action $action -Trigger $trigger `
    -Principal $principal -Settings $settings -Description 'Restore only the published ExitBoard-New backend at sign-in.'
