#requires -Version 5.1
<#
  Shared network plumbing for workers that pull release assets off GitHub.
  Dot-source it:  . 'D:\APP\upgrade-center\workers\lib\net-download.ps1'

  Why this exists -- 2026-08-28:

  Three upgrade attempts failed that afternoon, all on the same class of fault:
  a transient drop partway through a GitHub download or metadata call.

    15:35  CLIProxyAPI  Invoke-WebRequest -OutFile died with "received an
           unexpected EOF" 4 MB into a 20 MB zip. One bare call, no retry, no
           resume -- so a single dropped socket cost the whole run.
    15:44  omp          the resumable fallback ran, then died on ONE bare
           Invoke-RestMethod fetching release metadata. The retry-less call was
           the fallback's own single point of failure.
    15:52  omp          reported "GitHub budget exhausted 0/60" and refused to
           try. The budget probe sent neither the token nor the proxy, so it
           measured the ANONYMOUS bucket while a valid 5000/hour token sat in the
           environment. A false reading skipped the path that would have worked.

  The fixes those three want are identical, so they live here once:

    Invoke-GhApi              retries metadata calls, always sends the token,
                              always passes the proxy explicitly.
    Invoke-ResumableDownload  curl -C - so a drop costs one attempt, not the
                              whole transfer.
    Get-GhBudgetHint          probes the SAME bucket the real calls use.

  On the proxy, and why it is passed explicitly everywhere: Invoke-WebRequest and
  Invoke-RestMethod honour the WinINET system proxy (the Internet Options one),
  NOT HTTPS_PROXY. On this machine the system proxy happens to point at Clash, so
  bare calls appear to work -- but that is a silent dependency on an unrelated
  setting staying in sync, and it fails to nothing when Clash is reconfigured.
  curl.exe is the mirror image: it reads HTTPS_PROXY and ignores WinINET. Passing
  the URL explicitly to both is what makes them agree.

  NOTE: ASCII only -- PS 5.1 reads a BOM-less .ps1 as GBK and mangles non-ASCII,
        which breaks the parser at the next ASCII brace.
#>

# Clash / mihomo mixed port, same listener the rest of the upgrade center uses.
$script:GhProxyPort = 7897

# Returns the proxy URL when Clash is listening, else $null (meaning: go direct).
# Callers pass the result into the functions below rather than relying on ambient
# environment state, so a run's network path is decided in one place.
function Resolve-GhProxy {
  try {
    $l = @(Get-NetTCPConnection -LocalAddress '127.0.0.1' -LocalPort $script:GhProxyPort `
      -State Listen -ErrorAction SilentlyContinue)
    if ($l.Count -gt 0) { return "http://127.0.0.1:$($script:GhProxyPort)" }
  } catch {}
  return $null
}

# GH_TOKEN or GITHUB_TOKEN, whichever is set. Both names are accepted so the choice
# of name never matters; a token lifts the API cap from 60 to 5000 calls per hour
# and needs no scopes for public release metadata.
function Get-GhToken {
  $t = $env:GH_TOKEN
  if (-not $t) { $t = $env:GITHUB_TOKEN }
  return $t
}

function Get-GhHeaders([string]$UserAgent = 'upgrade-center') {
  $h = @{
    'User-Agent'           = $UserAgent
    'Accept'               = 'application/vnd.github+json'
    'X-GitHub-Api-Version' = '2022-11-28'
  }
  $t = Get-GhToken
  if ($t) { $h['Authorization'] = "Bearer $t" }
  return $h
}

<#
  A GitHub API call that survives a transient drop.

  -Raw returns the response object from Invoke-WebRequest instead of parsed JSON,
  for callers that need BaseResponse (the /releases/latest redirect trick) or the
  literal body (checksums.txt).

  Retries are cheap here: these are small calls, and the alternative -- what
  happened at 15:44 -- is losing an entire upgrade run to one bad socket.
#>
function Invoke-GhApi {
  param(
    [Parameter(Mandatory = $true)][string]$Uri,
    [string]$ProxyUrl,
    [string]$UserAgent  = 'upgrade-center',
    [int]$Attempts      = 4,
    [int]$TimeoutSec    = 30,
    [switch]$Raw
  )
  # Not named $args: that is an automatic variable inside a function, and assigning
  # to it is legal but shadows the real one for anything nested below.
  $req = @{ Uri = $Uri; Headers = (Get-GhHeaders $UserAgent)
            TimeoutSec = $TimeoutSec; ErrorAction = 'Stop' }
  if ($ProxyUrl) { $req['Proxy'] = $ProxyUrl }
  if ($Raw) { $req['UseBasicParsing'] = $true }

  for ($i = 1; $i -le $Attempts; $i++) {
    try {
      if ($Raw) { return Invoke-WebRequest @req } else { return Invoke-RestMethod @req }
    } catch {
      if ($i -eq $Attempts) { throw }
      Write-Host "     GitHub call attempt $i failed ($($_.Exception.Message)), retrying"
      Start-Sleep -Seconds (2 * $i)
    }
  }
}

<#
  Downloads $Url to $Target, resuming across attempts. This is the whole point:
  curl -C - continues from whatever is already on disk, so a dropped socket costs
  one attempt instead of the entire transfer.

  -Size is the expected byte count and doubles as the completion test. Pass 0 when
  it is unknown: the download then gets ONE attempt with no resume, because
  without a target size there is no way to tell a complete file from a truncated
  one, and resuming onto a complete file makes the server answer 416.

    --speed-limit/--speed-time turn a stalled node into a fast retry rather than a
      long hang.
    -sS silences curl's \r-driven progress meter, which would arrive in the GUI log
      as one enormous unreadable row. One line per attempt is printed instead.

  curl.exe reads HTTPS_PROXY from the environment and ignores WinINET, so the proxy
  is set for the child here rather than assumed.
#>
function Invoke-ResumableDownload {
  param(
    [Parameter(Mandatory = $true)][string]$Url,
    [Parameter(Mandatory = $true)][string]$Target,
    [long]$Size        = 0,
    [int]$MaxAttempts  = 8,
    [string]$ProxyUrl,
    [string]$UserAgent = 'upgrade-center'
  )
  $curl = Join-Path $env:SystemRoot 'System32\curl.exe'
  if (-not (Test-Path -LiteralPath $curl)) { throw "curl.exe not found at $curl" }

  # Scope the proxy to this download and put the caller's environment back after.
  $savedHttps = $env:HTTPS_PROXY; $savedHttp = $env:HTTP_PROXY; $savedNo = $env:NO_PROXY
  if ($ProxyUrl) {
    $env:HTTPS_PROXY = $ProxyUrl; $env:HTTP_PROXY = $ProxyUrl
    $env:NO_PROXY    = '127.0.0.1,localhost,::1'
  }
  try {
    if ($Size -le 0) {
      # Unknown size: one clean shot, no resume, no truncation test.
      if (Test-Path -LiteralPath $Target) { Remove-Item -LiteralPath $Target -Force }
      & $curl -sS -L --fail -o $Target --connect-timeout 20 `
              --speed-limit 20000 --speed-time 30 -H "User-Agent: $UserAgent" $Url
      if ($LASTEXITCODE -ne 0) { throw "curl exited $LASTEXITCODE downloading $Url" }
      return
    }

    for ($i = 1; $i -le $MaxAttempts; $i++) {
      $have = 0L
      if (Test-Path -LiteralPath $Target) { $have = (Get-Item -LiteralPath $Target).Length }
      # Never hand a complete file to curl -C -: the server answers 416 and curl fails.
      if ($have -ge $Size) { break }
      $pct = [math]::Floor($have * 100 / $Size)
      Write-Host ("     attempt $i/$MaxAttempts - have {0:N1} of {1:N1} MB ({2}%)" -f `
        ($have / 1MB), ($Size / 1MB), $pct)

      & $curl -sS -L --fail -C - -o $Target --connect-timeout 20 `
              --speed-limit 20000 --speed-time 30 -H "User-Agent: $UserAgent" $Url
      $rc = $LASTEXITCODE

      $now = 0L
      if (Test-Path -LiteralPath $Target) { $now = (Get-Item -LiteralPath $Target).Length }
      if ($now -ge $Size) { break }
      if ($rc -eq 0) {
        # curl claims success but the file is short: treat as a drop and retry.
        Write-Host "     stream ended early at $now bytes, retrying"
      } else {
        Write-Host "     curl exited $rc after $now bytes, retrying"
      }
      if ($now -le $have) {
        # No forward progress at all this attempt -- back off before burning another.
        Start-Sleep -Seconds 3
      }
    }

    $final = 0L
    if (Test-Path -LiteralPath $Target) { $final = (Get-Item -LiteralPath $Target).Length }
    if ($final -ne $Size) {
      throw "download incomplete after $MaxAttempts attempts: $final of $Size bytes"
    }
  } finally {
    $env:HTTPS_PROXY = $savedHttps; $env:HTTP_PROXY = $savedHttp; $env:NO_PROXY = $savedNo
  }
}

<#
  Asks GitHub how much API budget is left, measuring the SAME bucket the real calls
  use: same token, same proxy. /rate_limit is itself exempt, so this stays cheap
  even when everything else is being refused.

  Returns $null when the budget is not the problem, otherwise the lines to print.
  The distinction matters because callers use a non-null result to decide whether a
  fallback is even worth attempting -- and on 2026-08-28 a probe that silently
  measured the anonymous bucket made that decision wrongly.
#>
function Get-GhBudgetHint([string]$ProxyUrl) {
  try {
    $r = Invoke-GhApi -Uri 'https://api.github.com/rate_limit' -ProxyUrl $ProxyUrl `
                      -Attempts 2 -TimeoutSec 15
    $core = $r.resources.core
    if ($core.remaining -gt 0) { return $null }
    $reset = [DateTimeOffset]::FromUnixTimeSeconds([int64]$core.reset).ToLocalTime()
    $mins  = [math]::Ceiling(($reset - (Get-Date)).TotalMinutes)
    if ($mins -lt 1) { $mins = 1 }
    $lines = @(
      "GitHub API budget is exhausted ($($core.remaining)/$($core.limit) left).",
      "     Resets at $($reset.ToString('HH:mm:ss')), about $mins min from now -- retry after that."
    )
    if (Get-GhToken) {
      $lines += '     This is the TOKEN budget (5000/hour, per account), so the calls were ours.'
    } else {
      $lines += @(
        '     The anonymous cap is per IP and the proxy exit address is shared, so this can',
        '     trip without you having made 60 calls yourself. Setting GH_TOKEN or GITHUB_TOKEN',
        '     in the environment raises it to 5000/hour.'
      )
    }
    return $lines
  } catch { return $null }
}
