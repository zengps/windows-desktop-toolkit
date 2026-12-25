#requires -Version 5.1
<#
  Upgrade Center status probe.

  Prints one line per target in a pipe-delimited key=value form that the GUI
  parses. Values never contain '|' (they are sanitised below).

    id=<key>|label=<display name>|local=<installed>|latest=<available>|run=<state>|detail=<free text>

    run   : running | stopped | n/a | unknown
    latest: empty when not queried (-Remote absent) or when the query failed

  Local probing reads installed versions and process state. Only -Remote
  checks the npm registry and the WinGet catalog for available updates.

  Usage:
    powershell -File get-status.ps1            # local versions only, fast
    powershell -File get-status.ps1 -Remote    # also query what is available
    powershell -File get-status.ps1 -Only omp  # one target

  NOTE: all messages are ASCII on purpose -- PS 5.1 reads a BOM-less .ps1 as GBK
        and mangles any non-ASCII, breaking the parser. Do not add Chinese here.
#>
param(
  [switch]$Remote,
  [string]$Only = '',
  [switch]$CoreOnly
)

$ErrorActionPreference = 'SilentlyContinue'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}
try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch {}

$Registry   = 'https://registry.npmjs.org'
$CcDapp     = 'D:\APP\ClaudeCode'
$CcGlobal   = 'E:\npm-global'
$CodexHome  = 'D:\app\codex-cli'
$BunGlobal  = Join-Path $env:USERPROFILE '.bun\install\global'

function Emit([hashtable]$f) {
  $keys = @('id', 'label', 'local', 'latest', 'run', 'detail', 'check')
  $parts = foreach ($k in $keys) {
    $v = [string]$f[$k]
    $v = $v -replace '[|\r\n\t]', ' '
    "$k=$v"
  }
  Write-Output ($parts -join '|')
}

function Want([string]$id) { return (-not $Only) -or ($Only -eq $id) }

function Get-PkgVersion([string]$Root, [string]$Package) {
  $pkg = Join-Path $Root "node_modules\$Package\package.json"
  if (-not (Test-Path -LiteralPath $pkg)) { return $null }
  try { return (Get-Content -LiteralPath $pkg -Raw | ConvertFrom-Json).version } catch { return $null }
}

function Get-NpmLatest([string]$Package) {
  try {
    $r = Invoke-RestMethod -Uri "$Registry/$Package/latest" -TimeoutSec 20 `
      -Headers @{ 'User-Agent' = 'upgrade-center' }
    return $r.version
  } catch { return $null }
}

# ---------------- Claude Code ----------------
if (Want 'claudecode') {
  $pkg = '@anthropic-ai/claude-code'
  $vD = Get-PkgVersion $CcDapp   $pkg
  $vE = Get-PkgVersion $CcGlobal $pkg
  $local = ''
  if ($vD -and $vE) {
    $local = if ($vD -eq $vE) { $vD } else { "$vD / $vE" }
  } elseif ($vD) { $local = $vD } elseif ($vE) { $local = $vE } else { $local = 'not installed' }

  $procs = @(Get-Process -Name claude -ErrorAction SilentlyContinue)
  $detail = "D:\APP\ClaudeCode=$(if ($vD) { $vD } else { '-' })  E:\npm-global=$(if ($vE) { $vE } else { '-' })"
  if ($vD -and $vE -and $vD -ne $vE) { $detail = "TREES OUT OF SYNC  $detail" }
  if ($procs.Count -gt 0) { $detail += "  ($($procs.Count) session running)" }

  $latest = ''
  if ($Remote) { $latest = [string](Get-NpmLatest $pkg) }
  Emit @{
    id     = 'claudecode'
    label  = 'Claude Code'
    local  = $local
    latest = $latest
    run    = $(if ($procs.Count -gt 0) { 'running' } else { 'stopped' })
    detail = $detail
  }
}

# ---------------- Codex CLI ----------------
if (Want 'codex') {
  $pkg = '@openai/codex'
  $v = Get-PkgVersion $CodexHome $pkg
  $procs = @(Get-Process -Name codex -ErrorAction SilentlyContinue)
  $latest = ''
  if ($Remote) { $latest = [string](Get-NpmLatest $pkg) }
  Emit @{
    id     = 'codex'
    label  = 'Codex CLI'
    local  = $(if ($v) { $v } else { 'not installed' })
    latest = $latest
    run    = $(if ($procs.Count -gt 0) { 'running' } else { 'stopped' })
    detail = "$CodexHome  (CODEX_HOME=$CodexHome\home)"
  }
}

# ---------------- omp ----------------
if (Want 'omp') {
  $pkg = '@oh-my-pi/pi-coding-agent'
  # From 18.0.0 omp ships as one self-contained exe that rewrites itself in place
  # and never writes the bun global tree again, so that tree's package.json freezes
  # at the last bun-installed version and this probe reported a phantom upgrade
  # forever. Ask the binary; the tree is only a fallback for the pre-18 layout,
  # where omp.exe was a few-KB bun shim in front of node_modules.
  $ompExe  = Join-Path $env:USERPROFILE '.bun\bin\omp.exe'
  $treeVer = Get-PkgVersion $BunGlobal $pkg
  $v = $null
  $standalone = $false
  if (Test-Path -LiteralPath $ompExe) {
    try { $standalone = ((Get-Item -LiteralPath $ompExe).Length -gt 10MB) } catch {}
    try {
      $raw = [string](& $ompExe --version 2>&1 | Select-Object -First 1)
      $m = [regex]::Match($raw, '([0-9]+\.[0-9]+\.[0-9]+[^\s]*)')
      if ($m.Success) { $v = $m.Groups[1].Value }
    } catch {}
  }
  if (-not $v) { $v = $treeVer }
  $procs = @(Get-Process -Name omp -ErrorAction SilentlyContinue)
  $latest = ''
  if ($Remote) { $latest = [string](Get-NpmLatest $pkg) }
  if ($standalone) {
    $detail = "standalone exe  $ompExe"
    if ($treeVer -and $treeVer -ne $v) { $detail += "  (bun tree stuck at $treeVer, unused)" }
  } else {
    # Shim layout only: one native copy is right, more means the bun manifest pinned
    # an exact old version and every requester carried its own ~148 MB copy.
    $detail = "bun global  $BunGlobal"
    $natives = @(Get-ChildItem -LiteralPath (Join-Path $BunGlobal 'node_modules') -Recurse `
      -Filter 'pi_natives*.node' -File -ErrorAction SilentlyContinue)
    if ($natives.Count -gt 1) {
      $mb = [math]::Round((($natives | Measure-Object Length -Sum).Sum) / 1MB, 0)
      $detail += "  BLOATED: $($natives.Count) native copies, about $mb MB"
    }
  }
  if ($procs.Count -gt 0) { $detail += "  ($($procs.Count) session running)" }
  Emit @{
    id     = 'omp'
    label  = 'omp'
    local  = $(if ($v) { $v } else { 'not installed' })
    latest = $latest
    run    = $(if ($procs.Count -gt 0) { 'running' } else { 'stopped' })
    detail = $detail
  }
}

# ---------------- Desktop clients (manual GUI / explicit -Only) ----------------
if ($CoreOnly) { return }
. (Join-Path $PSScriptRoot '..\workers\lib\desktop-packages.ps1')
foreach ($desktopId in $DesktopTargets.Keys) {
  if (-not (Want $desktopId)) { continue }
  $package = $DesktopTargets[$desktopId]
  $installed = Get-DesktopInstall $package
  $row = @{
    id = $desktopId; label = $package.Label; local = 'not installed'; latest = ''
    run = 'n/a'; detail = $package.Id; check = ''
  }
  if ($installed) {
    $row.local = [string]$installed.Version
    $row.run = if (Test-DesktopRunning $installed) { 'running' } else { 'stopped' }
    if ($Remote) {
      try { $row.latest = [string](Get-DesktopOffer $package $installed) }
      catch { $row.check = 'failed'; $row.detail = $_.Exception.Message }
    }
  }
  Emit $row
}
