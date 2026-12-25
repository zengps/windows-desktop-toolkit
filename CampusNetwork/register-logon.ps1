# Current-user logon only. The desktop switch controls this task's Enabled flag.
$ErrorActionPreference = 'Stop'
$name = 'CampusNetwork-Logon'
$python = 'D:\APP\Python\pythonw.exe'
$script = Join-Path $PSScriptRoot 'srun.py'
$arguments = "-E -s -S -B `"$script`" daemon"
$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
foreach ($file in $python, $script) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing: $file" }
}
$existing = Get-ScheduledTask -TaskPath '\' -TaskName $name -ErrorAction SilentlyContinue
if ($existing) {
    if ($existing.Actions.Count -ne 1 -or $existing.Actions[0].Execute -ne $python -or
        $existing.Actions[0].Arguments -ne $arguments) {
        throw 'Another task uses this name. No changes made.'
    }
    $existing
    return
}
$action = New-ScheduledTaskAction -Execute $python -Argument $arguments -WorkingDirectory $PSScriptRoot
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
# No network condition: the whole point is to establish connectivity.
$settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -StartWhenAvailable `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero)
Register-ScheduledTask -TaskPath '\' -TaskName $name -Action $action -Trigger $trigger `
    -Principal $principal -Settings $settings -Description 'CampusNetwork: reconnect and authenticate at sign-in.'
