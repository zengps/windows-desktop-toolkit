#requires -Version 5.1
param(
  [Parameter(Mandatory = $true)]
  [ValidateSet('claude-desktop','chatgpt-desktop')]
  [string]$Target
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch {}
. (Join-Path $PSScriptRoot 'lib\desktop-packages.ps1')

function Get-DesktopPackageService($Package, $Install) {
  if (-not $Package.ServiceName -or -not $Install -or -not $Install.PackageFullName) { return }
  $name = $Package.ServiceName
  $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$name"
  if (-not (Test-Path -LiteralPath $key)) { return }
  $config = Get-ItemProperty -LiteralPath $key
  $binary = Join-Path $Install.Root $Package.ServiceExe
  if ($config.PackageFullName -eq $Install.PackageFullName -and ([string]$config.ImagePath).Trim('"') -eq $binary) {
    Get-Service -Name $name
  }
}

try {
  $package = $DesktopTargets[$Target]
  $before = Get-DesktopInstall $package
  if (-not $before) { throw "$($package.Label) not installed in the expected location" }
  if (Test-DesktopRunning $before) { throw "Close $($package.Label) before upgrading; no process was stopped." }
  $offer = Get-DesktopOffer $package $before
  if ($offer -le $before.Version -or (Test-DesktopVersionMatch $offer $before.Version)) {
    Write-Output "[OK] $($package.Label) has no newer applicable version ($($before.Version))."
    exit 0
  }

  Write-Output "[*] $($package.Label): $($before.Version) -> $offer"
  $restoreService = $false
  try {
    $after = $null
    if ($package.ServiceName) {
      # Packaged services outlive the UI and block AppX registration (0x80073D02).
      $service = Get-DesktopPackageService $package $before
      if ($service -and $service.Status -ne 'Stopped') {
        if (Test-DesktopRunning $before) { throw "Close $($package.Label) before upgrading; no process was stopped." }
        Write-Output "[*] Temporarily stopping the $($package.Label) service $($package.ServiceName)."
        try {
          Stop-Service -InputObject $service -NoWait -ErrorAction Stop
          $restoreService = $true
          $service.WaitForStatus('Stopped', [timespan]::FromSeconds(30))
        } catch {
          throw "Could not stop $($package.ServiceName): $($_.Exception.Message) Use the desktop Upgrade Center and approve the administrator prompt."
        }
        # Stopping the service may let Windows finish an earlier staged update.
        $after = Get-DesktopInstall $package
      }
    }

    if (-not $after -or ($after.Version -lt $offer -and -not (Test-DesktopVersionMatch $after.Version $offer))) {
      Install-DesktopOffer $package $before $offer
      $after = Get-DesktopInstall $package
    }
    if (-not $after -or $after.Version -le $before.Version -or
        ($after.Version -lt $offer -and -not (Test-DesktopVersionMatch $after.Version $offer))) {
      throw "Windows has not registered $offer for $($package.Label). Check the AppX deployment log for blocking apps, services, or registration errors."
    }
  } finally {
    if ($restoreService) {
      try {
        # Only restart a service that belongs to the package now registered for this user.
        $currentService = Get-DesktopPackageService $package (Get-DesktopInstall $package)
        if (-not $currentService) { throw 'No service matches the currently registered package; a mismatched service was not started.' }
        if ($currentService.Status -ne 'Running') {
          Start-Service -InputObject $currentService -ErrorAction Stop
          $currentService.WaitForStatus('Running', [timespan]::FromSeconds(30))
        }
        Write-Output "[*] Restored the $($package.Label) service $($package.ServiceName)."
      } catch {
        throw "Could not restore $($package.ServiceName): $($_.Exception.Message)"
      }
    }
  }
  Write-Output "[OK] $($package.Label) verified: $($after.Version)"
  exit 0
} catch {
  Write-Output "[!] $($_.Exception.Message)"
  exit 1
}
