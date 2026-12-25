#requires -Version 5.1
<#
  omp upgrade worker.

  omp is @oh-my-pi/pi-coding-agent installed through BUN, not npm:
    binary : C:\Users\<user>\.bun\bin\omp.exe
    tree   : C:\Users\<user>\.bun\install\global\node_modules\@oh-my-pi\...

  It ships its own updater (`omp update`), which is what this worker drives.
  The updater pulls a Rust native library from GitHub Releases, so a direct
  connection fails on this machine -- Clash on 127.0.0.1:7897 is switched on
  automatically for the child process when it is listening.

  Known failure mode: the bun global manifest can pin an outdated exact version
  of @oh-my-pi/pi-natives, which blocks hoisting and leaves one 148 MB copy of
  the native library per requester. This worker counts the copies afterwards and
  points at D:\APP\tools\omp-clean-reinstall.ps1 when there is more than one.

  Second known failure mode, and the reason for the fallback below: from 18.x the
  release asset is a ~143 MB self-contained exe, and omp downloads it in ONE
  streamed fetch with no retry and no resume (verified by reading the updater in
  the shipped binary). A single mid-transfer drop on the proxy discards the whole
  transfer. 2026-08-24: two consecutive runs died ~2m20s in with
  'The socket connection was closed unexpectedly' while the proxy was up and the
  token was valid -- the token cannot help here, the asset comes from a presigned
  release-assets.githubusercontent.com URL that ignores auth entirely.
  So when `omp update` fails, this worker retries the download itself with
  curl.exe -C - (resume), verifies size + sha256 from the GitHub release metadata,
  and swaps the exe in. Temp/backup files are named 'omp.exe.uc-<version>.*' so
  they can never collide with the updater's own 'omp.exe.<ts>.<pid>.<n>.*'.

  Usage:
    powershell -File upgrade-omp.ps1 [-Check] [-Force] [-NoProxy] [-NoFallback]

  NOTE: all messages are ASCII on purpose -- PS 5.1 reads a BOM-less .ps1 as GBK
        and mangles any non-ASCII, breaking the parser. Do not add Chinese here.
#>
param(
  [switch]$Check,      # report only, install nothing
  [switch]$Force,      # omp update --force
  [switch]$NoProxy,    # do not touch the proxy environment
  [switch]$NoFallback  # do not self-download when 'omp update' fails (diagnostics)
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}

$BunBin     = Join-Path $env:USERPROFILE '.bun\bin'
$OmpExe     = Join-Path $BunBin 'omp.exe'
$BunGlobal  = Join-Path $env:USERPROFILE '.bun\install\global'
$Manifest   = Join-Path $BunGlobal 'package.json'
$Package    = '@oh-my-pi/pi-coding-agent'
$ProxyPort  = 7897
$CleanScript = 'D:\APP\tools\omp-clean-reinstall.ps1'

# Fallback download. Repo / asset name are the same ones the updater in the binary
# uses; the worker only ever runs on Windows x64, so the asset name is fixed.
$Repo       = 'can1357/oh-my-pi'
$AssetName  = 'omp-windows-x64.exe'
$TempTag    = 'uc'   # marks OUR temp/backup files, never the updater's
$ProxyUrl   = $null  # set in [2/5] when the proxy is on; $null means go direct

function Info($m) { Write-Host "[*]  $m" -ForegroundColor Cyan }
function Ok($m)   { Write-Host "[OK] $m" -ForegroundColor Green }
function Warn($m) { Write-Host "[!]  $m" -ForegroundColor Yellow }

# Shared GitHub plumbing: Invoke-GhApi (retrying metadata calls), Get-GhBudgetHint
# (probes the bucket our calls actually use) and Invoke-ResumableDownload. The three
# used to live in this file; upgrade-cliproxyapi.ps1 needs the identical three, so
# they moved to lib\ rather than being copied.
. (Join-Path $PSScriptRoot 'lib\net-download.ps1')

# From 18.0.0 omp rewrites $OmpExe in place and stops updating the bun global tree,
# so the tree's package.json freezes at the last bun-installed version. Reading it
# made a successful update look like a no-op ('17.4.2 -> 17.4.2'). Ask the binary;
# the tree is only a fallback for the pre-18 shim layout or an unrunnable exe.
function Get-InstalledVersion {
  if (Test-Path -LiteralPath $OmpExe) {
    try {
      $raw = [string](& $OmpExe --version 2>&1 | Select-Object -First 1)
      $m = [regex]::Match($raw, '([0-9]+\.[0-9]+\.[0-9]+[^\s]*)')
      if ($m.Success) { return $m.Groups[1].Value }
    } catch {}
  }
  $pkg = Join-Path $BunGlobal "node_modules\$Package\package.json"
  if (-not (Test-Path -LiteralPath $pkg)) { return $null }
  try { return (Get-Content -LiteralPath $pkg -Raw | ConvertFrom-Json).version } catch { return $null }
}

# Runs omp and returns its combined output as a single string.
# EAP is relaxed locally: under Stop, PS 5.1 turns the first stderr line of a
# native command captured with 2>&1 into a terminating error, which hid omp's
# own failure text behind a NativeCommandError block.
function Invoke-Omp([string[]]$OmpArgs) {
  $ErrorActionPreference = 'Continue'
  $out = & $OmpExe @OmpArgs 2>&1
  return (($out | ForEach-Object { [string]$_ }) -join "`n")
}

# The budget probe, the retrying GitHub call and the resumable download all live in
# the shared library now -- upgrade-cliproxyapi.ps1 needs exactly the same three, and
# a second copy here would be a second place to fix. Get-GhBudgetHint replaces the
# local Get-GitHubLimitHint (same contract: $null means the budget is not the problem).

# ---------------------------------------------------------------- fallback path
# Reads the release metadata for one exact version and returns @{url; size; digest}.
# Applies the same checks the updater does, because they are what makes an unsigned
# 143 MB download safe to install: the tag must match, the release must be published
# (not draft/prerelease), exactly one asset may carry the name, and it must advertise
# a sha256 digest. No digest means we refuse rather than install unverified.
function Get-ReleaseAsset([string]$Version) {
  $tag = "v$Version"
  # Invoke-GhApi carries the token, passes the proxy explicitly and retries -- this
  # single metadata call is the fallback's own point of failure, and on 2026-08-28
  # 15:44 one transient drop here killed a run that the resumable download below
  # would otherwise have completed.
  $rel = Invoke-GhApi -Uri "https://api.github.com/repos/$Repo/releases/tags/$tag" -ProxyUrl $ProxyUrl
  if ($rel.tag_name -ne $tag)      { throw "release tag mismatch: asked $tag, got $($rel.tag_name)" }
  if ($rel.draft -or $rel.prerelease) { throw "release $tag is not a published stable release" }
  $hit = @($rel.assets | Where-Object { $_.name -eq $AssetName })
  if ($hit.Count -ne 1)            { throw "release $tag has $($hit.Count) assets named $AssetName" }
  $a = $hit[0]
  if ($a.state -ne 'uploaded')     { throw "asset $AssetName is not fully uploaded (state=$($a.state))" }
  $size = 0
  if (-not [int64]::TryParse([string]$a.size, [ref]$size) -or $size -le 0) {
    throw "asset $AssetName reports an invalid size ($($a.size))"
  }
  $m = [regex]::Match([string]$a.digest, '^sha256:([0-9a-f]{64})$', 'IgnoreCase')
  if (-not $m.Success) { throw "asset $AssetName has no usable sha256 digest ('$($a.digest)')" }

  return @{ url    = "https://github.com/$Repo/releases/download/$tag/$AssetName"
            size   = $size
            digest = $m.Groups[1].Value.ToLower() }
}

# Deletes our own leftovers (a killed run can strand a .new). Scoped to the uc- tag
# so the updater's own temp/backup files are never touched.
function Remove-UcLeftovers {
  $dir = Split-Path -Parent $OmpExe
  $n = 0
  foreach ($f in @(Get-ChildItem -LiteralPath $dir -Filter "omp.exe.$TempTag-*" -File -ErrorAction SilentlyContinue)) {
    try { Remove-Item -LiteralPath $f.FullName -Force -ErrorAction Stop; $n++ } catch {}
  }
  return $n
}

# Verifies the download and swaps it in. Same trick the updater uses: rename the old
# exe aside rather than overwrite it, because Windows locks a running image against
# writes but still allows a rename -- so this does not disturb live omp sessions.
# The backup survives until the new exe has proven it reports the expected version;
# only then is it deleted, so a bad binary is always recoverable.
function Install-OmpBinary([string]$Version, [hashtable]$Asset) {
  $new = "$OmpExe.$TempTag-$Version.new"
  $bak = "$OmpExe.$TempTag-$Version.bak"
  try {
    Info "downloading $AssetName ($('{0:N1}' -f ($Asset.size/1MB)) MB) with resume..."
    Invoke-ResumableDownload -Url $Asset.url -Target $new -Size $Asset.size -ProxyUrl $ProxyUrl

    Info 'verifying sha256...'
    $got = (Get-FileHash -LiteralPath $new -Algorithm SHA256).Hash.ToLower()
    if ($got -ne $Asset.digest) {
      throw "digest mismatch: expected $($Asset.digest), got $got"
    }
    Ok "verified sha256:$got"

    Info 'installing...'
    Move-Item -LiteralPath $OmpExe -Destination $bak -Force
    try {
      Move-Item -LiteralPath $new -Destination $OmpExe -Force
    } catch {
      Move-Item -LiteralPath $bak -Destination $OmpExe -Force   # put the old one back
      throw
    }

    $after = Get-InstalledVersion
    if ($after -ne $Version) {
      Move-Item -LiteralPath $OmpExe -Destination $new -Force
      Move-Item -LiteralPath $bak -Destination $OmpExe -Force
      throw "installed exe reports '$after', expected '$Version'; restored the previous exe"
    }
    Remove-Item -LiteralPath $bak -Force -ErrorAction SilentlyContinue
    return $after
  } finally {
    if (Test-Path -LiteralPath $new) { Remove-Item -LiteralPath $new -Force -ErrorAction SilentlyContinue }
  }
}

Write-Host ''
Write-Host '================================================================'
Write-Host '  omp upgrade'
Write-Host '================================================================'

# ---- [1/5] preflight ----
Info '[1/5] Checking the install...'
if (-not (Test-Path -LiteralPath $OmpExe)) {
  throw "omp.exe not found at $OmpExe -- install it with: bun install -g $Package"
}
$cur = Get-InstalledVersion
Write-Host "     exe            : $OmpExe"
Write-Host "     current version: $(if ($cur) { $cur } else { 'unknown' })"

$running = @()
try { $running = @(Get-Process -Name omp -ErrorAction SilentlyContinue) } catch {}
if ($running.Count -gt 0) {
  $ids = ($running | ForEach-Object { $_.Id }) -join ', '
  Write-Host "     $($running.Count) omp session(s) running (PID $ids)"
  # Pre-18 this said the sessions WOULD be disturbed, because omp.exe was a bun shim
  # and the JS was read live out of the global node_modules tree. From 18.0.0 the exe
  # is self-contained and the updater renames it aside rather than writing over it
  # (Windows locks a running image against writes but still permits a rename), so
  # running sessions are not interrupted -- they just stay on the old build.
  Write-Host '     they keep running the current build; restart them to pick up the new one'
}

# ---- [2/5] proxy ----
Info '[2/5] Preparing the network...'
if ($NoProxy) {
  Write-Host '     -NoProxy given, leaving the environment untouched'
} else {
  $listening = Get-NetTCPConnection -LocalAddress '127.0.0.1' -LocalPort $ProxyPort -State Listen `
    -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($listening) {
    $url = "http://127.0.0.1:$ProxyPort"
    $env:HTTP_PROXY  = $url
    $env:HTTPS_PROXY = $url
    $env:NO_PROXY    = '127.0.0.1,localhost,::1'
    $ProxyUrl        = $url   # the fallback's GitHub calls need it passed explicitly
    Ok "proxy on: $url (Clash, PID $($listening.OwningProcess))"
  } else {
    Warn "nothing is listening on 127.0.0.1:$ProxyPort -- omp pulls its native library from"
    Warn '     GitHub Releases and a direct connection usually resets. Start Clash if this fails.'
  }
}

# omp reads GH_TOKEN / GITHUB_TOKEN itself and inherits them from this process, so
# nothing needs forwarding. Just state which case we are in, so that a rate-limit
# failure further down is immediately interpretable in the log.
$ghTok = $env:GH_TOKEN
if (-not $ghTok) { $ghTok = $env:GITHUB_TOKEN }
if ($ghTok) {
  Ok 'GitHub token found in the environment (API budget 5000/hour)'
} else {
  Write-Host '     no GH_TOKEN/GITHUB_TOKEN: GitHub API calls are anonymous, capped at 60/hour per IP'
}

# ---- [3/5] check ----
Info '[3/5] Asking omp what is available...'
$checkOut = Invoke-Omp @('update', '--check')
$checkCode = $LASTEXITCODE
Write-Host $checkOut
$latest = $null
$m = [regex]::Match($checkOut, 'New version available:\s*([0-9][^\s]*)')
if ($m.Success) { $latest = $m.Groups[1].Value }
if ($checkCode -ne 0) {
  if (-not $latest -and $checkOut -notmatch 'Current version:\s*') {
    throw "omp update --check exited $checkCode"
  }
  Warn "omp update --check exited $checkCode after reporting the current version; continuing"
}

if ($Check) {
  Write-Host ''
  if ($latest) { Ok "update available: $cur -> $latest" } else { Ok "already up to date ($cur)" }
  Write-Host ''
  exit 0
}
if (-not $latest -and -not $Force) {
  Ok "Already on the latest version ($cur). Use -Force to reinstall."
  exit 0
}

# ---- [4/5] update ----
Info '[4/5] Running the omp updater...'
$updArgs = @('update')
if ($Force) { $updArgs += '--force' }
& $OmpExe @updArgs
$code = $LASTEXITCODE

$now = Get-InstalledVersion
if ($code -ne 0) {
  # A real budget exhaustion blocks the fallback too (it needs the same release
  # metadata API), so report and stop rather than pull 143 MB for nothing.
  # Get-GhBudgetHint measures the SAME bucket our calls use -- token + proxy -- so a
  # non-null hint really does mean this path is closed. The predecessor of this probe
  # sent neither, read the anonymous 0/60 on 2026-08-28 15:52, and skipped a fallback
  # that would have worked.
  $hint = Get-GhBudgetHint $ProxyUrl
  if ($hint) {
    foreach ($h in $hint) { Warn $h }
    throw "omp update exited $code (installed version still reads '$now')"
  }

  if ($now -eq $latest) {
    # The exe is already the target: the updater got the binary in and failed
    # somewhere after the swap. Nothing to download.
    Warn "omp update exited $code but the exe already reads '$now' -- treating as installed"
  } elseif ($NoFallback) {
    Warn '-NoFallback given, not attempting the self-download'
    throw "omp update exited $code (installed version still reads '$now')"
  } elseif (-not $latest) {
    Warn 'no target version was parsed from the check output, cannot self-download'
    throw "omp update exited $code (installed version still reads '$now')"
  } else {
    Warn "omp update exited $code -- its downloader has no retry or resume, so a"
    Warn '     dropped socket loses the whole transfer. Retrying with resume.'
    $stale = Remove-UcLeftovers
    if ($stale -gt 0) { Write-Host "     cleared $stale leftover temp file(s) from an interrupted run" }
    $asset = Get-ReleaseAsset -Version $latest
    $now = Install-OmpBinary -Version $latest -Asset $asset
    Ok "fallback install succeeded: $now"
  }
} elseif ($latest -and $now -ne $latest) {
  # omp update can exit 0 without replacing the exe; that is a failed upgrade.
  throw "updater exited 0 but the tree reads '$now', expected '$latest'"
}

# ---- [5/5] native library sanity ----
# Only meaningful in the pre-18 bun shim layout: one copy is correct, more means the bun
# manifest pinned an exact old version so every requester carried its own ~148 MB copy.
# From 18.0.0 the exe is self-contained, there is no bun global tree, and the native
# library lives in ~/.omp/natives/<version>/ which omp prunes on its own.
$treeRoot = Join-Path $BunGlobal 'node_modules'
if (-not (Test-Path -LiteralPath $treeRoot)) {
  Info '[5/5] Checking the layout...'
  Ok 'self-contained exe, no bun global tree to audit'
} else {
  Info '[5/5] Counting native library copies...'
  $natives = @()
  try {
    $natives = @(Get-ChildItem -LiteralPath $treeRoot -Recurse `
      -Filter 'pi_natives*.node' -File -ErrorAction SilentlyContinue)
  } catch {}
  if ($natives.Count -le 1) {
    Ok "native library copies: $($natives.Count)"
  } else {
    $mb = [math]::Round((($natives | Measure-Object Length -Sum).Sum) / 1MB, 0)
    Warn "native library copies: $($natives.Count) (about $mb MB)"
    Warn "     the bun global tree is bloated. Fix it with:"
    Warn "     powershell -File $CleanScript"
  }
  if (Test-Path -LiteralPath $Manifest) {
    try {
      $deps = (Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json).dependencies
      $pinAgent   = $deps.$Package
      $pinNatives = $deps.'@oh-my-pi/pi-natives'
      if ($pinAgent -and $pinNatives -and $pinAgent -ne $pinNatives) {
        Warn "bun manifest pins disagree: $Package=$pinAgent, pi-natives=$pinNatives"
        Warn '     this is what causes the bloat above; the clean reinstall script resolves it'
      }
    } catch {}
  }
}

Write-Host ''
Ok "omp upgrade complete: $(if ($cur) { $cur } else { 'unknown' }) -> $now"
Write-Host ''
exit 0
