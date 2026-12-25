# Reviewed source for the task's inline action; loading this file does not stop anything.
# launch-hidden.vbs starts exactly: "<node>" "<script>" (no switches or extra argv).
function Stop-ClaudeMonitor {
    $ErrorActionPreference = 'Stop'
    $PSModuleAutoLoadingPreference = 'None'
    $env:PSModulePath = 'C:\Windows\System32\WindowsPowerShell\v1.0\Modules'
    if ($args.Count) { throw 'No arguments permitted.' }
    $node = 'D:\APP\ClaudeCode\node\node.exe'
    $pattern = '\A(?:"D:\\APP\\ClaudeCode\\node\\node\.exe"|D:\\APP\\ClaudeCode\\node\\node\.exe)[ \t]+(?:"D:\\APP\\claude-monitor\\monitor\.js"|D:\\APP\\claude-monitor\\monitor\.js)[ \t]*\z'
    $matcher = [regex]::new($pattern, 'IgnoreCase,CultureInvariant')
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    function Matches($row) {
        return ($null -ne $row -and $row.SessionId -eq $session -and
            [string]::Equals($row.ExecutablePath, $node, [StringComparison]::OrdinalIgnoreCase) -and
            $matcher.IsMatch([string]$row.CommandLine))
    }
    # Ignore the writable lock and heartbeat. Never open a path on D:.
    $target = $null
    $query = [wmisearcher]("SELECT * FROM Win32_Process WHERE Name='node.exe' AND SessionId=" + $session)
    foreach ($row in $query.Get()) {
        if (Matches $row) {
            if ($null -ne $target) { throw 'Ambiguous monitor identity; nothing stopped.' }
            $target = $row
        }
    }
    if ($null -eq $target) { return }
    $candidateId = [int]$target.ProcessId
    $p = [Diagnostics.Process]::GetProcessById($candidateId)
    try {
        # .NET Framework Process caches this open process handle; Kill() uses it.
        # Keep it through the WMI refresh and termination, never kill by PID.
        $null = $p.Handle
        $snapshot = @(([wmisearcher]("SELECT * FROM Win32_Process WHERE ProcessId=" + $candidateId)).Get())
        if ($snapshot.Count -ne 1 -or !(Matches $snapshot[0])) { throw 'Monitor identity changed.' }
        $now = $snapshot[0]
        $owner = $now.PSBase.InvokeMethod('GetOwnerSid', $null, $null)
        if ($owner.ReturnValue -ne 0 -or $owner.Sid -cne $sid) { throw 'Monitor owner mismatch.' }
        # WMI timestamps have microseconds; FILETIME has 100ns ticks.
        $ticks = $p.StartTime.ToUniversalTime().Ticks
        if ($now.CreationDate -cne $target.CreationDate -or
            $now.ConvertToDateTime($now.CreationDate).ToUniversalTime().Ticks -ne ($ticks - $ticks % 10) -or
            $p.HasExited) { throw 'Monitor instance changed.' }
        $p.Kill()
        if (!$p.WaitForExit(5000)) { throw 'Monitor exit not confirmed.' }
    } finally { $p.Dispose() }
}
