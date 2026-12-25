#requires -Version 5.1
<#
  Codex CLI upgrade worker.

  The install at D:\app\codex-cli is an npm GLOBAL-mode install redirected with
  --prefix: the shims (codex, codex.cmd, codex.ps1) sit at the prefix root, there
  is no package.json and no node_modules\.bin. Reinstalling in local mode would
  move the shims and break codex-cli.cmd, so -g is passed on purpose.

  CODEX_HOME (D:\app\codex-cli\home) holds config and sessions. npm never touches
  it, but this worker refuses to run if that directory is missing, because that
  would mean the layout is not what we think it is.

  Usage:
    powershell -File upgrade-codex-cli.ps1 [-Force] [-Version 0.147.0]

  Rollback: npm install -g @openai/codex@<oldver> --prefix D:\app\codex-cli

  NOTE: all messages are ASCII on purpose -- PS 5.1 reads a BOM-less .ps1 as GBK
        and mangles any non-ASCII, breaking the parser. Do not add Chinese here.
#>
param(
  [switch]$Force,
  [string]$Version
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}
try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch {}

. (Join-Path $PSScriptRoot 'lib\npm-run.ps1')

$Package  = '@openai/codex'
$Registry = 'https://registry.npmjs.org'
$Home_    = 'D:\app\codex-cli'
$CodexCfg = Join-Path $Home_ 'home'

# npm has no deadline of its own: a stalled transfer keeps `npm install` running
# forever and there is nothing above it to notice. 20 minutes is far past any
# healthy run here. See workers\lib\npm-run.ps1 for the incident behind this.
$InstallDeadlineSec = 1200

function Info($m) { Write-Host "[*]  $m" -ForegroundColor Cyan }
function Ok($m)   { Write-Host "[OK] $m" -ForegroundColor Green }
function Warn($m) { Write-Host "[!]  $m" -ForegroundColor Yellow }

function Resolve-Npm {
  $cmd = Get-Command npm.cmd -ErrorAction SilentlyContinue
  if ($cmd) { return $cmd.Source }
  foreach ($p in @('E:\npm-global\npm.cmd', 'C:\Program Files\nodejs\npm.cmd')) {
    if (Test-Path -LiteralPath $p) { return $p }
  }
  throw 'npm not found on PATH and not at any known fallback location'
}

function Get-InstalledVersion {
  $pkg = Join-Path $Home_ "node_modules\$Package\package.json"
  if (-not (Test-Path -LiteralPath $pkg)) { return $null }
  try { return (Get-Content -LiteralPath $pkg -Raw | ConvertFrom-Json).version } catch { return $null }
}

# a > b -> 1, a < b -> -1, equal -> 0. Prerelease suffixes really are ignored: the
# '-beta.1' tail is cut off first, because merely deleting non-digit characters
# would fold it into an extra numeric component and rank 2.2.0-beta.1 above 2.2.0.
function Compare-Ver([string]$a, [string]$b) {
  $pa = @((($a -split '[-+]')[0] -replace '[^0-9.]', '').Split('.') | Where-Object { $_ -ne '' } | ForEach-Object { [int]$_ })
  $pb = @((($b -split '[-+]')[0] -replace '[^0-9.]', '').Split('.') | Where-Object { $_ -ne '' } | ForEach-Object { [int]$_ })
  $n = [Math]::Max($pa.Count, $pb.Count)
  for ($i = 0; $i -lt $n; $i++) {
    $x = 0; if ($i -lt $pa.Count) { $x = $pa[$i] }
    $y = 0; if ($i -lt $pb.Count) { $y = $pb[$i] }
    if ($x -gt $y) { return 1 }
    if ($x -lt $y) { return -1 }
  }
  return 0
}

$npm    = Resolve-Npm
$proxy  = Resolve-NpmProxy
$common = Get-NpmCommonArgs $Registry $proxy

Write-Host ''
Write-Host '================================================================'
Write-Host '  Codex CLI upgrade'
Write-Host '================================================================'
Write-Host "     npm : $npm"
Write-Host "     home: $Home_"
if ($proxy) {
  Write-Host "     proxy: $proxy"
} else {
  Warn 'nothing is listening on 127.0.0.1:7897 -- npm goes direct to registry.npmjs.org'
}

# ---- [1/4] preflight ----
Info '[1/4] Checking the install layout...'
if (-not (Test-Path -LiteralPath $Home_)) { throw "install root not found: $Home_" }
if (-not (Test-Path -LiteralPath $CodexCfg)) {
  throw "CODEX_HOME not found at $CodexCfg -- the layout is not what this worker expects, aborting"
}
if (Test-Path -LiteralPath (Join-Path $Home_ 'package.json')) {
  Warn 'a package.json exists at the prefix root: this tree may have been reinstalled in local mode'
}
$cur = Get-InstalledVersion
Write-Host "     current version: $(if ($cur) { $cur } else { 'not installed' })"

$running = @()
try { $running = @(Get-Process -Name codex -ErrorAction SilentlyContinue) } catch {}
if ($running.Count -gt 0) {
  Warn "$($running.Count) codex process(es) running (PID $((($running | ForEach-Object { $_.Id }) -join ', ')))"
  Warn '     npm may fail to replace a locked binary; close them if the install errors out'
}

# ---- [2/4] resolve the target version ----
Info '[2/4] Resolving the target version...'
$target = $Version
if (-not $target) {
  # The registry's own JSON endpoint, same call core\get-status.ps1 makes, so the
  # worker and the GUI's "latest" column cannot disagree. `npm view` sat here
  # before and had no timeout of its own.
  $irm = @{
    Uri        = "$Registry/$Package/latest"
    TimeoutSec = 30
    Headers    = @{ 'User-Agent' = 'upgrade-center' }
  }
  if ($proxy) { $irm['Proxy'] = $proxy }
  try {
    $target = [string](Invoke-RestMethod @irm).version
  } catch {
    throw "could not read the latest version from $Registry : $($_.Exception.Message)"
  }
}
if (-not $target) { throw 'could not resolve the latest version from the registry' }
Write-Host "     target version : $target"

# An explicit -Version is an instruction, not a suggestion, so it is honoured in
# either direction. Without it the target came from the registry, where only a
# strictly newer build is worth installing. Before this, -Version <older> silently
# did nothing and still reported 'already on the latest version'.
$pinned = [bool]$Version
if ($cur -and -not $Force -and (Compare-Ver $target $cur) -ne 1 -and -not ($pinned -and $target -ne $cur)) {
  Ok "Already on $cur. Use -Force to reinstall, or -Version to pin a different build."
  exit 0
}
if ($pinned -and $cur -and (Compare-Ver $target $cur) -eq -1) {
  Warn "$cur -> $target is a DOWNGRADE, proceeding because -Version was given"
}

# ---- [3/4] install ----
Info "[3/4] Installing $Package@$target (global mode, prefix $Home_) ..."
$npmArgs = @('install', '-g', "$Package@$target", '--prefix', $Home_) + $common
$code = Invoke-NpmWithDeadline -Npm $npm -NpmArgs $npmArgs `
          -DeadlineSec $InstallDeadlineSec -Label 'npm install (codex)'

# ---- [4/4] verify ----
Info '[4/4] Verifying...'
$now = Get-InstalledVersion
if ($code -eq 124) { throw "npm was killed after $InstallDeadlineSec s; the tree is left incomplete" }
if ($code -ne 0) { throw "npm exited $code (installed version now reads '$now')" }
if ($now -ne $target) { throw "npm reported success but the tree reads '$now', expected '$target'" }
foreach ($shim in @('codex.cmd', 'codex.ps1', 'codex')) {
  if (-not (Test-Path -LiteralPath (Join-Path $Home_ $shim))) {
    Warn "shim missing after install: $shim -- codex-cli.cmd may not launch"
  }
}

Write-Host ''
Ok "Codex CLI upgrade complete: $(if ($cur) { $cur } else { 'none' }) -> $now"
Write-Host "     launcher: $Home_\codex-cli.cmd (CODEX_HOME stays at $CodexCfg)"
Write-Host ''
exit 0
