#requires -Version 5.1
<##
  Scheduled unattended updater for Upgrade Center.

  Missed runs are skipped until the next scheduled time. A handled worker
  failure is logged and the next target continues.
  This file is ASCII-only because Windows PowerShell 5.1 reads BOM-less scripts
  using the system code page.
#>
$ErrorActionPreference = 'Stop'

$Root = 'D:\APP\upgrade-center'
$LogDir = Join-Path $Root 'logs'
$VarDir = Join-Path $Root 'var'
$MutexName = 'Local\UpgradeCenterUpdate'
$Stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$LogFile = Join-Path $LogDir "auto-$Stamp.log"
$TempBase = Join-Path $VarDir "auto-$Stamp-$PID"
$StatusOut = "$TempBase-status.out"
$StatusErr = "$TempBase-status.err"
$Mutex = $null
$MutexHeld = $false

$Targets = @(
  @{ Id = 'claudecode';Label = 'Claude Code';    Worker = "$Root\workers\upgrade-claude-code.ps1" },
  @{ Id = 'codex';     Label = 'Codex CLI';      Worker = "$Root\workers\upgrade-codex-cli.ps1" },
  @{ Id = 'omp';       Label = 'omp';            Worker = "$Root\workers\upgrade-omp.ps1" }
)

function Write-Log([string]$Text) {
  $Text | Out-File -LiteralPath $LogFile -Append -Encoding utf8
}

function Trim-AutoLogs {
  try {
    $files = @(Get-ChildItem -LiteralPath $LogDir -Filter 'auto-*.log' -File -ErrorAction SilentlyContinue |
      Sort-Object Name)
    if ($files.Count -gt 30) {
      $files | Select-Object -First ($files.Count - 30) | Remove-Item -Force -ErrorAction SilentlyContinue
    }
  } catch {}
}

function Stop-Tree([System.Diagnostics.Process]$Process) {
  if ($null -eq $Process) { return }
  try {
    if (-not $Process.HasExited) {
      & taskkill.exe /PID $Process.Id /T /F 2>&1 | Out-Null
    }
  } catch {}
}

function File-Length([string]$Path) {
  try {
    if (Test-Path -LiteralPath $Path) { return (Get-Item -LiteralPath $Path).Length }
  } catch {}
  return 0
}

function Invoke-Child([string]$Script, [string]$Arguments, [string]$OutPath, [string]$ErrPath,
                      [int]$StallMinutes = 15, [int]$TotalMinutes = 120) {
  Remove-Item -LiteralPath $OutPath, $ErrPath -Force -ErrorAction SilentlyContinue
  $argLine = '-NoProfile -NoLogo -NonInteractive -ExecutionPolicy Bypass -File "' + $Script + '"'
  if ($Arguments) { $argLine += ' ' + $Arguments }
  $p = $null
  try {
    # Use the same no-console CMD/file-redirection path as npm-run.ps1. WindowStyle Hidden
    # alone can allocate a console first and hide it only after it has flashed.
    $powerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $env:ComSpec
    $psi.Arguments = '/d /s /c ""' + $powerShell + '" ' + $argLine + ' > "' + $OutPath + '" 2> "' + $ErrPath + '""'
    $psi.WorkingDirectory = $Root
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $p = [System.Diagnostics.Process]::Start($psi)
    $started = Get-Date
    $lastActivity = $started
    $lastSize = 0
    $timedOut = $false
    while (-not $p.HasExited) {
      Start-Sleep -Seconds 5
      $p.Refresh()
      $size = (File-Length $OutPath) + (File-Length $ErrPath)
      if ($size -ne $lastSize) {
        $lastSize = $size
        $lastActivity = Get-Date
      }
      $now = Get-Date
      if (($now - $lastActivity).TotalMinutes -ge $StallMinutes -or
          ($now - $started).TotalMinutes -ge $TotalMinutes) {
        $timedOut = $true
        Stop-Tree $p
        break
      }
    }
    if (-not $p.HasExited) { $p.WaitForExit(20000) }
    $code = if ($p.HasExited) { $p.ExitCode } else { -1 }
    $out = if (Test-Path -LiteralPath $OutPath) { Get-Content -LiteralPath $OutPath -Raw } else { '' }
    $err = if (Test-Path -LiteralPath $ErrPath) { Get-Content -LiteralPath $ErrPath -Raw } else { '' }
    return [pscustomobject]@{ Code = $code; Output = $out; Error = $err; TimedOut = $timedOut }
  } catch {
    if ($p) { Stop-Tree $p }
    return [pscustomobject]@{ Code = -1; Output = ''; Error = $_.Exception.Message; TimedOut = $false }
  } finally {
    if ($p) { try { $p.Dispose() } catch {} }
  }
}

function Parse-Status([string]$Text) {
  $items = @{}
  foreach ($line in ($Text -split "`r?`n")) {
    $line = $line.Trim()
    if (-not $line.StartsWith('id=')) { continue }
    $f = @{}
    foreach ($part in ($line -split '\|')) {
      $i = $part.IndexOf('=')
      if ($i -gt 0) { $f[$part.Substring(0, $i)] = $part.Substring($i + 1) }
    }
    if ($f.ContainsKey('id')) { $items[$f['id']] = $f }
  }
  return $items
}

function Version-Parts([string]$Value) {
  if ([string]::IsNullOrWhiteSpace($Value)) { return $null }
  $t = ($Value -split '[-+]')[0]
  $parts = $t -split '\.'
  $numbers = @()
  foreach ($part in $parts) {
    $n = 0
    if (-not [int]::TryParse($part, [ref]$n) -or $n -lt 0) { return $null }
    $numbers += $n
  }
  return $numbers
}

function Needs-Update($Status) {
  if ($null -eq $Status -or -not $Status.ContainsKey('latest')) { return $false }
  $latest = [string]$Status['latest']
  $local = [string]$Status['local']
  $detail = [string]$Status['detail']
  if ([string]::IsNullOrWhiteSpace($latest) -or $local -eq 'not installed' -or $local -eq 'unknown') { return $false }
  if ($detail -match 'OUT OF SYNC') { return $true }
  $a = Version-Parts $latest
  $b = Version-Parts $local
  if ($null -eq $a -or $null -eq $b) { return ($latest -ne $local) }
  $n = [Math]::Max($a.Count, $b.Count)
  for ($i = 0; $i -lt $n; $i++) {
    $x = if ($i -lt $a.Count) { $a[$i] } else { 0 }
    $y = if ($i -lt $b.Count) { $b[$i] } else { 0 }
    if ($x -gt $y) { return $true }
    if ($x -lt $y) { return $false }
  }
  return $false
}

try {
  New-Item -ItemType Directory -Force -Path $LogDir, $VarDir | Out-Null
  Write-Log ('Upgrade Center automatic update ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))
  Trim-AutoLogs

  $Mutex = New-Object System.Threading.Mutex($false, $MutexName)
  try {
    if (-not $Mutex.WaitOne(0)) {
      Write-Log 'SKIP: another manual or automatic update is running.'
      exit 0
    }
    $MutexHeld = $true
  } catch [System.Threading.AbandonedMutexException] {
    $MutexHeld = $true
    Write-Log 'WARN: recovered an abandoned update lock.'
  }

  Write-Log 'Checking remote versions.'
  $status = Invoke-Child "$Root\core\get-status.ps1" '-Remote -CoreOnly' $StatusOut $StatusErr 4 4
  if ($status.TimedOut) {
    Write-Log 'SKIP: remote status check timed out; no update was started.'
    exit 0
  }
  if ($status.Code -ne 0) {
    Write-Log ('SKIP: remote status check exited with code ' + $status.Code + '; no update was started.')
    if ($status.Error) { Write-Log ('STDERR: ' + $status.Error.TrimEnd()) }
    exit 0
  }
  $statusMap = Parse-Status $status.Output
  $selected = @()
  foreach ($target in $Targets) {
    if (-not (Test-Path -LiteralPath $target.Worker)) {
      Write-Log ('SKIP: worker missing for ' + $target.Label + ': ' + $target.Worker)
      continue
    }
    $item = $null
    if ($statusMap.ContainsKey($target.Id)) { $item = $statusMap[$target.Id] }
    if (Needs-Update $item) {
      $selected += [pscustomobject]@{ Target = $target; Status = $item }
      Write-Log ('QUEUED: ' + $target.Label + ' ' + $item['local'] + ' -> ' + $item['latest'])
    } elseif ($null -eq $item -or [string]::IsNullOrWhiteSpace([string]$item['latest'])) {
      Write-Log ('SKIP: no remote version for ' + $target.Label + '.')
    } else {
      Write-Log ('OK: ' + $target.Label + ' is current (' + $item['local'] + ').')
    }
  }

  if ($selected.Count -eq 0) {
    Write-Log 'DONE: no confirmed updates.'
    exit 0
  }

  foreach ($entry in $selected) {
    $target = $entry.Target
    Write-Log ('START: ' + $target.Label)
    $outPath = "$TempBase-$($target.Id).out"
    $errPath = "$TempBase-$($target.Id).err"
    $result = Invoke-Child $target.Worker '' $outPath $errPath
    if ($result.Output) { Write-Log $result.Output.TrimEnd() }
    if ($result.Error) { Write-Log ('STDERR: ' + $result.Error.TrimEnd()) }
    if ($result.TimedOut) {
      Write-Log ('FAIL: ' + $target.Label + ' exceeded the no-output or total runtime limit; process tree ended.')
    } elseif ($result.Code -eq 0) {
      Write-Log ('DONE: ' + $target.Label)
    } else {
      Write-Log ('FAIL: ' + $target.Label + ' exited with code ' + $result.Code + '; continuing.')
    }
  }
  Write-Log 'DONE: automatic update pass finished.'
} catch {
  try { Write-Log ('FAIL: scheduler wrapper error: ' + $_.Exception.Message) } catch {}
} finally {
  Get-ChildItem -Path "$TempBase*" -File -ErrorAction SilentlyContinue |
    Remove-Item -Force -ErrorAction SilentlyContinue
  if ($MutexHeld -and $Mutex) {
    try { $Mutex.ReleaseMutex() } catch {}
  }
  if ($Mutex) { try { $Mutex.Dispose() } catch {} }
}

# A handled update failure must not turn into a scheduler retry loop.
exit 0
