#requires -Version 5.1
<#
  Shared npm plumbing for the npm-based workers (Claude Code, Codex CLI).
  Dot-source it:  . (Join-Path $PSScriptRoot 'lib\npm-run.ps1')

  Why this exists -- 2026-08-25, Claude Code 2.1.245:

  That release moved the CLI into a per-platform NATIVE binary shipped as an
  optionalDependency (@anthropic-ai/claude-code-win32-x64: 121 MB compressed,
  384 MB unpacked). Earlier releases were a ~2 MB JS bundle. Three consequences
  bit at once:

    1. npm prints NOTHING while it streams and unpacks those 384 MB. In the GUI
       the log froze at "[3/4] Installing ..." for 43 minutes and looked hung
       while it was in fact still writing at ~100 KB/s.
    2. Direct registry.npmjs.org measured 169 KB/s on this link (12 minutes for
       the tarball); the same registry through the local Clash proxy measured
       2.1 MB/s (under a minute). The registry is unchanged either way, so npm's
       own integrity check still covers the payload.
    3. `& npm install` never returns on a stalled transfer and nothing above it
       had a deadline, so one bad socket wedged the whole upgrade run.

  Invoke-NpmWithDeadline fixes 1 and 3: it prints a heartbeat carrying the bytes
  the npm process tree has actually written, and it kills the tree when the
  deadline expires instead of waiting forever. Resolve-NpmProxy fixes 2.

  NOTE: ASCII only -- PS 5.1 reads a BOM-less .ps1 as GBK and mangles non-ASCII,
        which breaks the parser at the next ASCII brace.
#>

# Clash / mihomo mixed port. upgrade-omp.ps1 already depends on this listener, so
# the whole upgrade center behaves consistently: use it when it is up, say so when
# it is not, never fail because of it.
$script:NpmProxyPort = 7897

function Resolve-NpmProxy {
  try {
    $listening = @(Get-NetTCPConnection -State Listen -LocalPort $script:NpmProxyPort -ErrorAction SilentlyContinue)
    if ($listening.Count -gt 0) { return "http://127.0.0.1:$($script:NpmProxyPort)" }
  } catch {}
  return $null
}

# npm flags every install in this project should carry.
#   --no-audit/--no-fund  two registry round trips that tell us nothing here
#   --no-progress         output is a pipe, not a TTY; the bar would be noise
#   --foreground-scripts  postinstall places the native binary; hiding its output
#                         is how a 500-byte stub install passes for a good one
#   --fetch-timeout       10 min per request: large payload, slow link
function Get-NpmCommonArgs([string]$Registry, [string]$ProxyUrl) {
  $a = @(
    '--registry', $Registry,
    '--no-audit', '--no-fund', '--no-progress',
    '--foreground-scripts',
    '--fetch-timeout', '600000',
    '--fetch-retries', '3'
  )
  if ($ProxyUrl) {
    $a += @('--proxy', $ProxyUrl, '--https-proxy', $ProxyUrl, '--noproxy', '127.0.0.1,localhost,::1')
  }
  return $a
}

# Total bytes written by a process and everything under it. This is the number
# that distinguishes "slow" from "dead": during the 43-minute stall the npm tree
# was writing ~100 KB/s the whole time.
function Get-TreeWriteBytes([int]$RootPid) {
  try {
    $all = @(Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId, WriteTransferCount -ErrorAction Stop)
  } catch {
    return -1
  }
  $want = New-Object 'System.Collections.Generic.HashSet[int]'
  [void]$want.Add($RootPid)
  # Process trees here are at most powershell -> cmd -> node -> script, so a few
  # passes settle it; bail out as soon as a pass adds nothing.
  for ($i = 0; $i -lt 6; $i++) {
    $added = $false
    foreach ($p in $all) {
      if ($want.Contains([int]$p.ParentProcessId) -and -not $want.Contains([int]$p.ProcessId)) {
        [void]$want.Add([int]$p.ProcessId)
        $added = $true
      }
    }
    if (-not $added) { break }
  }
  $sum = [long]0
  foreach ($p in $all) {
    if ($want.Contains([int]$p.ProcessId) -and $p.WriteTransferCount) { $sum += [long]$p.WriteTransferCount }
  }
  return $sum
}

<#
  Runs npm with a wall-clock deadline and a liveness heartbeat.

  Output handling: npm's stdout/stderr are redirected BY CMD into a file, which
  this function tails and re-prints as the run proceeds. Two rejected options and
  why they do not work here:

    * Inheriting the parent's handles. Measured: a child started with
      UseShellExecute=false AND CreateNoWindow=true has nowhere to write, and its
      output is dropped on the floor. That silently emptied the npm section of
      every upgrade log -- the exact stretch that was hardest to read during the
      2026-08-25 stall.
    * .NET pipe redirection (RedirectStandardOutput). The pipe then has to be
      drained by this thread, but this thread is busy sleeping between heartbeats,
      so a chatty npm would fill the buffer and block -- reintroducing the hang.

  Tailing a file has neither problem: cmd owns the write end, nothing can block,
  and the caller's pipe (the one the Upgrade Center reads) receives every line.

  Returns the npm exit code, or 124 when the deadline killed it.
#>
function Invoke-NpmWithDeadline {
  param(
    [Parameter(Mandatory = $true)][string]$Npm,
    [Parameter(Mandatory = $true)][string[]]$NpmArgs,
    [int]$DeadlineSec   = 2400,
    [int]$HeartbeatSec  = 30,
    [string]$Label      = 'npm'
  )

  # workers\lib -> workers -> upgrade-center, then var\ for scratch files.
  $varDir = Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'var'
  if (-not (Test-Path -LiteralPath $varDir)) {
    New-Item -ItemType Directory -Path $varDir -Force | Out-Null
  }
  $outFile = Join-Path $varDir ('npm-output-' + $PID + '.txt')
  if (Test-Path -LiteralPath $outFile) { Remove-Item -LiteralPath $outFile -Force -ErrorAction SilentlyContinue }

  $quoted = @()
  foreach ($a in $NpmArgs) {
    if ($a -match '[\s"]') { $quoted += ('"' + $a + '"') } else { $quoted += $a }
  }

  $psi = New-Object System.Diagnostics.ProcessStartInfo
  $psi.FileName        = $env:ComSpec
  # cmd's own rule: with /c the outermost pair of quotes is stripped, so the
  # program path keeps its quotes and paths with spaces survive.
  $psi.Arguments       = '/c ""' + $Npm + '" ' + ($quoted -join ' ') + ' > "' + $outFile + '" 2>&1"'
  $psi.UseShellExecute = $false
  $psi.CreateNoWindow  = $true

  # Re-prints whatever npm has written since line $Done and returns the new count.
  # Line-counting rather than byte offsets: npm's output is a few dozen lines, and
  # counting lines cannot split one that is still being written.
  function Write-NewLines([string]$Path, [int]$Done) {
    if (-not (Test-Path -LiteralPath $Path)) { return $Done }
    $lines = @(Get-Content -LiteralPath $Path -ErrorAction SilentlyContinue)
    for ($i = $Done; $i -lt $lines.Count; $i++) { Write-Host $lines[$i] }
    if ($lines.Count -gt $Done) { return $lines.Count }
    return $Done
  }

  $emitted = 0

  $p = [System.Diagnostics.Process]::Start($psi)
  $sw        = [System.Diagnostics.Stopwatch]::StartNew()
  $nextBeat  = $HeartbeatSec
  $lastBytes = [long]-1

  while (-not $p.HasExited -and $sw.Elapsed.TotalSeconds -lt $DeadlineSec) {
    Start-Sleep -Milliseconds 500

    $emitted = Write-NewLines $outFile $emitted

    if ($sw.Elapsed.TotalSeconds -lt $nextBeat) { continue }
    $nextBeat += $HeartbeatSec

    $bytes = Get-TreeWriteBytes $p.Id
    $delta = ''
    if ($lastBytes -ge 0 -and $bytes -ge 0) {
      $rate = [int](($bytes - $lastBytes) / $HeartbeatSec / 1024)
      $delta = " ({0} KB/s)" -f $rate
    }
    $lastBytes = $bytes
    if ($bytes -ge 0) {
      Write-Host ("     ... {0} running {1:N0}s, written {2:N0} MB{3}" -f `
        $Label, $sw.Elapsed.TotalSeconds, ($bytes / 1MB), $delta)
    } else {
      Write-Host ("     ... {0} running {1:N0}s" -f $Label, $sw.Elapsed.TotalSeconds)
    }
  }

  $killed = $false
  if (-not $p.HasExited) {
    Write-Host ("[!]  {0} hit the {1}s deadline with no result, killing the process tree (PID {2})" -f `
      $Label, $DeadlineSec, $p.Id) -ForegroundColor Yellow
    # taskkill /T because the real work is a grandchild (cmd -> node); killing only
    # the parent leaves npm running while this script reports a failure.
    # taskkill writes to stderr when the process exited meanwhile; under the
    # callers' EAP=Stop that line would throw before $killed is set.
    & { $ErrorActionPreference = 'Continue'; & taskkill.exe /PID $p.Id /T /F 2>&1 | Out-Null }
    $killed = $true
  }
  $p.WaitForExit(15000) | Out-Null

  # Whatever npm managed to say, including on the way out.
  $emitted = Write-NewLines $outFile $emitted
  Remove-Item -LiteralPath $outFile -Force -ErrorAction SilentlyContinue

  if ($killed) { return 124 }
  return $p.ExitCode
}
