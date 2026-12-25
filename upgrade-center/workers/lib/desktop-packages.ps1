#requires -Version 5.1
# Shared by the status probe and the manual desktop upgrade worker.
$DesktopTargets = [ordered]@{
  'claude-desktop' = @{ Label = 'Claude Desktop'; Id = 'Anthropic.Claude'; InstallerType = 'msix'; Family = 'Claude_pzs8sxrjxfjjc'; Appx = 'Claude'; ServiceName = 'CoworkVMService'; ServiceExe = 'app\resources\cowork-svc.exe' }
  'chatgpt-desktop' = @{ Label = 'ChatGPT Desktop'; Id = 'OpenAI.ChatGPT'; InstallerType = 'msix'; Family = 'OpenAI.Codex_2p2nqsd0c76g0'; Appx = 'OpenAI.Codex'; ServiceName = 'CodexSandboxService.OpenAI.Codex'; ServiceExe = 'app\resources\codex-windows-sandbox-service.exe' }
}

function Get-DesktopInstall($Package) {
  $app = Get-AppxPackage -Name $Package.Appx -ErrorAction SilentlyContinue |
    Where-Object { $_.PackageFamilyName -eq $Package.Family } |
    Sort-Object Version -Descending | Select-Object -First 1
  if ($app) { return @{ Version = [version]$app.Version; Root = $app.InstallLocation; PackageFullName = $app.PackageFullName } }
}

function Test-DesktopRunning($Install) {
  $prefix = $Install.Root.TrimEnd('\') + '\'
  foreach ($p in (Get-Process -Name Claude,Codex,ChatGPT -ErrorAction SilentlyContinue)) {
    try {
      if ($p.Path -and $p.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    } catch {}
  }
  return $false
}

function Get-DesktopWinget {
  $cmd = Get-Command winget.exe -CommandType Application -ErrorAction SilentlyContinue
  if ($cmd) { return $cmd.Source }
  $fallback = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\winget.exe'
  if (Test-Path -LiteralPath $fallback) { return $fallback }
}

function Test-DesktopVersionMatch([version]$A, [version]$B) {
  return $A.Major -eq $B.Major -and $A.Minor -eq $B.Minor -and
    [Math]::Max(0, $A.Build) -eq [Math]::Max(0, $B.Build) -and
    [Math]::Max(0, $A.Revision) -eq [Math]::Max(0, $B.Revision)
}

function Get-DesktopOffer($Package, $Install) {
  $winget = Get-DesktopWinget
  if (-not $winget) { throw 'WinGet is not installed' }
  # list, not show: the catalog version is not necessarily an applicable upgrade.
  $out = & $winget list --id $Package.Id --exact --source winget --accept-source-agreements --disable-interactivity 2>&1
  if ($LASTEXITCODE -ne 0) { throw ('WinGet list failed for {0} (0x{1:X8})' -f $Package.Id, [int]$LASTEXITCODE) }
  $id = [regex]::Escape($Package.Id)
  $m = [regex]::Match(($out -join "`n"), "(?m)\s$id\s+(?<local>[0-9]+(?:\.[0-9]+){1,3})(?:[ \t]+(?<offer>[0-9]+(?:\.[0-9]+){1,3}))?[ \t]*\r?$")
  if (-not $m.Success) { throw "WinGet returned no recognized installed version for $($Package.Id)" }
  if (-not (Test-DesktopVersionMatch ([version]$m.Groups['local'].Value) $Install.Version)) {
    throw "WinGet matched a different installation of $($Package.Id)"
  }
  if ($m.Groups['offer'].Success) { return [version]$m.Groups['offer'].Value }
  return $Install.Version
}

function Install-DesktopOffer($Package, $Install, [version]$Offer) {
  if (Test-DesktopRunning $Install) { throw "Close $($Package.Label) before upgrading; no process was stopped." }
  $winget = Get-DesktopWinget
  if (-not $winget) { throw 'WinGet is not installed' }
  # Restrict Claude to MSIX: the same catalog also publishes an unrelated EXE installation path.
  & $winget upgrade --id $Package.Id --exact --source winget --installer-type $Package.InstallerType `
    --version ([string]$Offer) --silent --accept-package-agreements --accept-source-agreements --disable-interactivity
  $code = $LASTEXITCODE
  if (('{0:X8}' -f [int]$code) -eq '80073D28') {
    throw 'Windows requires administrator approval for this MSIX service (0x80073D28). Run Upgrade Center as administrator and retry only this item.'
  }
  if ($code -ne 0) { throw ('WinGet upgrade failed for {0} (0x{1:X8})' -f $Package.Id, [int]$code) }
}
