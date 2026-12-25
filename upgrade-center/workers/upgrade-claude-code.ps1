#requires -Version 5.1
<#
  Claude Code upgrade worker.

  This machine has TWO independent Claude Code npm trees. Upgrading only one of
  them silently desyncs the desktop shortcuts from the PATH command, so this
  worker handles both by default:

    dapp   D:\APP\ClaudeCode        local-mode install (package.json at the root)
                                    used by Launch-ClaudeCode.cmd and the
                                    per-project launchers
    global E:\npm-global            npm global prefix, provides the `claude`
                                    command on PATH

  Usage:
    powershell -File upgrade-claude-code.ps1 [-Tree both|dapp|global] [-Force]
               [-Version 2.1.234]

  -Force reinstalls the same version. -Version pins an exact version instead of
  whatever the registry reports as latest.

  Rollback: every run backs up package.json / package-lock.json next to the
  originals as *.bak-<oldver>-<timestamp>. Restore those and rerun npm install.

  SIZE: since 2.1.245 the CLI is a per-platform NATIVE binary pulled in as an
  optionalDependency (@anthropic-ai/claude-code-win32-x64: 121 MB compressed,
  384 MB unpacked); before that it was a ~2 MB JS bundle. npm is silent for the
  whole transfer and unpack, so this worker prints a heartbeat and enforces a
  deadline -- see workers\lib\npm-run.ps1 for the incident this came from.

  VERIFY: the wrapper's package.json carries the new version long before the
  payload lands, so the version string alone cannot tell a finished install from
  a killed one. bin\claude.exe starts as a 500-byte stub and the postinstall
  replaces it with the native binary, so its size is what gets checked.

  NOTE: all messages are ASCII on purpose -- PS 5.1 reads a BOM-less .ps1 as GBK
        and mangles any non-ASCII, breaking the parser. Do not add Chinese here.
#>
param(
  [ValidateSet('both', 'dapp', 'global')]
  [string]$Tree = 'both',
  [switch]$Force,
  [string]$Version
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}
try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch {}

. (Join-Path $PSScriptRoot 'lib\npm-run.ps1')

$Package  = '@anthropic-ai/claude-code'
$Registry = 'https://registry.npmjs.org'
$DappHome = 'D:\APP\ClaudeCode'
$GlobHome = 'E:\npm-global'
$ts       = Get-Date -Format 'yyyyMMdd-HHmmss'

# The stub npm ships is 500 bytes; the native binary is hundreds of MB. Any floor
# between the two catches "postinstall never ran", and a low one stays correct if
# the binary ever shrinks.
$MinNativeBytes = 20MB

# Installing 384 MB over a slow link takes minutes; 40 stays generous without
# letting a dead socket hold the GUI forever.
$InstallDeadlineSec = 2400

function Info($m) { Write-Host "[*]  $m" -ForegroundColor Cyan }
function Ok($m)   { Write-Host "[OK] $m" -ForegroundColor Green }
function Warn($m) { Write-Host "[!]  $m" -ForegroundColor Yellow }

function Resolve-Npm {
  $cmd = Get-Command npm.cmd -ErrorAction SilentlyContinue
  if ($cmd) { return $cmd.Source }
  foreach ($p in @("$GlobHome\npm.cmd", 'C:\Program Files\nodejs\npm.cmd', "$DappHome\node\npm.cmd")) {
    if (Test-Path -LiteralPath $p) { return $p }
  }
  throw 'npm not found on PATH and not at any known fallback location'
}

# Reads the version out of an installed tree. Returns $null when absent.
function Get-TreeVersion([string]$Root) {
  $pkg = Join-Path $Root "node_modules\$Package\package.json"
  if (-not (Test-Path -LiteralPath $pkg)) { return $null }
  try { return (Get-Content -LiteralPath $pkg -Raw | ConvertFrom-Json).version } catch { return $null }
}

# The one file that proves the install finished. npm's cmd-shim points `claude` at
# node_modules\<pkg>\bin\claude.exe in both tree layouts, and the postinstall
# hardlinks the native binary over the stub that ships in the tarball -- so this
# path is both the entry point and the completion marker.
function Get-EntryBinary([string]$Root) {
  Join-Path $Root "node_modules\$Package\bin\claude.exe"
}

# Returns a list of problems; empty means the tree is genuinely usable. Checking
# the version string alone used to report success on a half-written tree.
function Get-TreeProblems([string]$Root, [string]$Want, [bool]$Global) {
  $problems = @()

  $ver = Get-TreeVersion $Root
  if ($ver -ne $Want) { $problems += "wrapper package reads '$ver', expected '$Want'" }

  $bin = Get-EntryBinary $Root
  if (-not (Test-Path -LiteralPath $bin)) {
    $problems += "missing $bin"
  } else {
    $size = (Get-Item -LiteralPath $bin).Length
    if ($size -lt $MinNativeBytes) {
      $problems += ("{0} is only {1:N0} bytes: the postinstall never replaced the stub with the native binary" -f $bin, $size)
    }
  }

  # Global mode writes the shims at the prefix root, and those are what PATH
  # resolves. An interrupted run moved them aside and left no `claude` at all.
  if ($Global) {
    foreach ($shim in @('claude.cmd', 'claude.ps1')) {
      $p = Join-Path $Root $shim
      if (-not (Test-Path -LiteralPath $p)) { $problems += "missing shim $p" }
    }
  }

  return $problems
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

function Backup-Manifest([string]$Root, [string]$OldVer) {
  foreach ($name in @('package.json', 'package-lock.json')) {
    $src = Join-Path $Root $name
    if (Test-Path -LiteralPath $src) {
      $tag = if ($OldVer) { $OldVer } else { 'unknown' }
      Copy-Item -LiteralPath $src -Destination "$src.bak-$tag-$ts" -Force -ErrorAction SilentlyContinue
    }
  }
}

# npm cannot overwrite a locked claude.exe. It renames it to *.exe.old.* and the
# upgrade still lands, but the running session keeps the old code until restart.
function Report-Running([string]$Root) {
  $procs = @()
  try {
    $procs = @(Get-Process -Name claude -ErrorAction SilentlyContinue |
      Where-Object { $_.Path -and $_.Path.ToLower().StartsWith($Root.ToLower()) })
  } catch {}
  if ($procs.Count -gt 0) {
    $ids = ($procs | ForEach-Object { $_.Id }) -join ', '
    Warn "$($procs.Count) claude.exe still running from this tree (PID $ids)"
    Warn '     the files are replaced anyway, but those sessions keep the old build until you restart them'
  }
}

$npm = Resolve-Npm
$proxy = Resolve-NpmProxy
$common = Get-NpmCommonArgs $Registry $proxy

Write-Host ''
Write-Host '================================================================'
Write-Host '  Claude Code upgrade'
Write-Host '================================================================'
Write-Host "     npm: $npm"
if ($proxy) {
  Write-Host "     proxy: $proxy  (measured 2.1 MB/s vs 169 KB/s direct on this link)"
} else {
  Warn 'nothing is listening on 127.0.0.1:7897 -- npm goes direct to registry.npmjs.org,'
  Warn '     which measured 169 KB/s here, about 12 minutes for the 121 MB payload'
}

# ---- [1/4] resolve the target version ----
Info '[1/4] Resolving the target version...'
$target = $Version
if (-not $target) {
  # The registry's own JSON endpoint, same call core\get-status.ps1 makes, so the
  # worker and the GUI's "latest" column can never disagree. `npm view` was used
  # here before and had no timeout of its own.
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
Write-Host "     target version: $target"

# ---- [2/4] decide which trees need work ----
$trees = @()
if ($Tree -eq 'both' -or $Tree -eq 'dapp') {
  $trees += [pscustomobject]@{ Name = 'D:\APP\ClaudeCode'; Root = $DappHome; Global = $false }
}
if ($Tree -eq 'both' -or $Tree -eq 'global') {
  $trees += [pscustomobject]@{ Name = 'E:\npm-global';     Root = $GlobHome; Global = $true }
}

Info '[2/4] Current state:'
foreach ($t in $trees) {
  $cur = Get-TreeVersion $t.Root
  # Nothing installed means nothing to diagnose; the install below covers it.
  $bad = @()
  if ($cur) { $bad = @(Get-TreeProblems $t.Root $cur $t.Global) }
  $t | Add-Member -NotePropertyName Current  -NotePropertyValue $cur -Force
  $t | Add-Member -NotePropertyName Problems -NotePropertyValue $bad -Force
  $shown = 'not installed'
  if ($cur) { $shown = $cur }
  if ($bad.Count -gt 0) { $shown = "$shown (INCOMPLETE)" }
  Write-Host ("     {0,-22} {1}" -f $t.Name, $shown)
  foreach ($b in $bad) { Write-Host ("       - {0}" -f $b) }
}

# An explicit -Version is an instruction, not a suggestion, so it is honoured in
# either direction. Without it the target came from the registry, where only a
# strictly newer build is worth installing. Before this, -Version <older> silently
# did nothing and still reported 'already on the latest version'.
#
# A tree whose version already matches but whose payload is incomplete also needs
# work: that state used to be invisible and self-perpetuating, because the version
# check said "nothing to do" while `claude` was a 500-byte stub.
$pinned = [bool]$Version
$todo = @($trees | Where-Object {
  $Force -or -not $_.Current -or $_.Problems.Count -gt 0 -or
  ($pinned -and $target -ne $_.Current) -or (Compare-Ver $target $_.Current) -eq 1
})
if ($todo.Count -eq 0) {
  Ok "Every selected tree is already on $target and complete. Use -Force to reinstall."
  exit 0
}

# ---- [3/4] install ----
$failed = @()
foreach ($t in $todo) {
  Info "[3/4] Installing $Package@$target into $($t.Name) ..."
  if ($t.Current -and (Compare-Ver $target $t.Current) -eq -1) {
    Warn "$($t.Current) -> $target is a DOWNGRADE, proceeding because -Version was given"
  }
  if ($t.Current -eq $target -and $t.Problems.Count -gt 0) {
    Warn "the tree already reads $target but is incomplete, reinstalling to finish it"
  }
  Report-Running $t.Root
  Backup-Manifest $t.Root $t.Current

  # Repairing a half-written tree means clearing the remains first, and it has to
  # include the WRAPPER package, not just the native one.
  #
  # The native binary is put in place by the wrapper's postinstall (install.cjs
  # hardlinks it over the 500-byte stub). npm only runs that script when it
  # actually installs the wrapper, so deleting the native package alone gets the
  # payload re-fetched while the stub stays a stub -- measured: detection fired,
  # npm reported success, and bin\claude.exe was still 500 bytes. Removing the
  # wrapper too forces a real install and with it the postinstall.
  #
  # Local mode hoists the native package to the tree root, global mode nests it
  # under the wrapper, so both locations are swept.
  $bin = Get-EntryBinary $t.Root
  if ((Test-Path -LiteralPath $bin) -and (Get-Item -LiteralPath $bin).Length -lt $MinNativeBytes) {
    foreach ($stale in @(
      (Join-Path $t.Root "node_modules\$Package-win32-x64"),
      (Join-Path $t.Root "node_modules\$Package\node_modules\$Package-win32-x64"),
      (Join-Path $t.Root "node_modules\$Package")
    )) {
      if (Test-Path -LiteralPath $stale) {
        Warn "removing the incomplete install at $stale"
        Remove-Item -LiteralPath $stale -Recurse -Force -ErrorAction SilentlyContinue
      }
    }
  }

  # Global mode puts the shims at the prefix root; local mode writes a package.json
  # there. Each tree was created one way or the other and must stay that way.
  $npmArgs = @('install')
  if ($t.Global) { $npmArgs += '-g' }
  $npmArgs += @("$Package@$target", '--prefix', $t.Root)
  $npmArgs += $common

  $code = Invoke-NpmWithDeadline -Npm $npm -NpmArgs $npmArgs `
            -DeadlineSec $InstallDeadlineSec -Label "npm install ($($t.Name))"

  $now = Get-TreeVersion $t.Root
  $bad = @(Get-TreeProblems $t.Root $target $t.Global)
  if ($code -eq 124) {
    Warn "npm was killed after $InstallDeadlineSec s for $($t.Name); the tree is left incomplete"
    $failed += $t.Name
  } elseif ($code -ne 0) {
    Warn "npm exited $code for $($t.Name) (installed version now reads '$now')"
    $failed += $t.Name
  } elseif ($bad.Count -gt 0) {
    Warn "npm reported success but $($t.Name) is not usable:"
    foreach ($b in $bad) { Warn "       - $b" }
    $failed += $t.Name
  } else {
    $size = (Get-Item -LiteralPath (Get-EntryBinary $t.Root)).Length
    Ok ("{0}: {1} -> {2} (native binary {3:N0} bytes)" -f $t.Name, $t.Current, $now, $size)
  }
}

# ---- [4/4] refresh the SessionStart notifier cache ----
Info '[4/4] Refreshing the update-check cache...'
$cache = Join-Path $DappHome '.update-check.json'
try {
  [pscustomobject]@{
    latest    = $target
    checkedAt = (Get-Date -Format 'yyyy-MM-dd HH:mm')
  } | ConvertTo-Json | Set-Content -LiteralPath $cache -Encoding utf8
  Ok "wrote $cache"
} catch {
  Warn "could not write $cache : $($_.Exception.Message)"
}

Write-Host ''
if ($failed.Count -gt 0) {
  Warn ("FAILED trees: {0}" -f ($failed -join ', '))
  Write-Host ''
  exit 1
}
Ok "Claude Code is on $target in every selected tree."
Write-Host '     Restart any running claude session to pick up the new build.'
Write-Host ''
exit 0
