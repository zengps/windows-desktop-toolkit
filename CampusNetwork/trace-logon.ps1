# Install a time-limited offline observer for the current interactive user.
param([switch]$Unregister, [ValidateRange(1, 14)][int]$Days = 7)
$ErrorActionPreference = 'Stop'
$name = 'CampusNetworkTrace'
$python = 'D:\APP\Python\pythonw.exe'
$script = Join-Path $PSScriptRoot 'boot_trace.py'
$arguments = "-E -s -B `"$script`""
$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$existing = Get-ScheduledTask -TaskPath '\' -TaskName $name -ErrorAction SilentlyContinue
if ($existing) {
    if ($existing.Actions.Count -ne 1 -or $existing.Actions[0].Execute -ne $python -or
        $existing.Actions[0].Arguments -ne $arguments) {
        throw 'Another task uses this name. No changes made.'
    }
    if ($Unregister) {
        if ($existing.State -eq 'Running') { $existing | Stop-ScheduledTask }
        $existing | Unregister-ScheduledTask -Confirm:$false
        return
    }
}
if ($Unregister) { return }
foreach ($file in $python, $script) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing: $file" }
}
$action = New-ScheduledTaskAction -Execute $python -Argument $arguments -WorkingDirectory $PSScriptRoot
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$trigger.EndBoundary = (Get-Date).AddDays($Days).ToString('s')
if ($existing) {
    if ($existing.Triggers.Count -ne 1 -or $existing.Triggers[0].CimClass.CimClassName -ne 'MSFT_TaskLogonTrigger') {
        throw 'Unexpected trigger; not replacing it.'
    }
    # Only extend the observation window. Do not interrupt the current log.
    Set-ScheduledTask -TaskPath '\' -TaskName $name -Trigger $trigger | Out-Null
    if ($existing.State -eq 'Ready') { Start-ScheduledTask -TaskPath '\' -TaskName $name }
    return
}
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 65) `
    -RestartCount 2 -RestartInterval (New-TimeSpan -Minutes 1) -DeleteExpiredTaskAfter (New-TimeSpan -Hours 2)
Register-ScheduledTask -TaskPath '\' -TaskName $name -Action $action -Trigger $trigger `
    -Principal $principal -Settings $settings -Description 'Temporary local campus Wi-Fi diagnostics; no network required.' -Force | Out-Null
Start-ScheduledTask -TaskPath '\' -TaskName $name
