#requires -Version 7.2
# 仅构建；不执行监工、自启登记、登录、切桥、发布或升级。
[CmdletBinding()]
param([ValidateSet('all','omp','claude','bridge','upgrade','tablet','campus','legacy','new')][string]$Target='all')
$ErrorActionPreference = 'Stop'
$targets = [ordered]@{
  omp = @('omp-monitor','OmpMonitor.exe')
  claude = @('claude-monitor','ClaudeMonitor.exe')
  bridge = @('omp-bridge','OmpBridge.exe')
  upgrade = @('upgrade-center','UpgradeCenter.exe')
  tablet = @('tablet-usb','TabletUsb.exe')
  campus = @('CampusNetwork','CampusNet.exe')
  legacy = @('exitboard','ExitBoard.exe')
  new = @('exitboard','ExitBoard-New.exe')
}
foreach ($k in $targets.Keys) {
  if ($Target -ne 'all' -and $Target -ne $k) { continue }
  $dir = Join-Path $PSScriptRoot $targets[$k][0]
  $image = Join-Path $dir ('bin/' + $targets[$k][1])
  Push-Location $dir
  try {
    if ($k -eq 'tablet') {
      $stage = Join-Path $dir 'build-stage'
      & ./build.ps1 -OutputDirectory $stage
      New-Item -ItemType Directory -Force -Path (Split-Path $image) | Out-Null
      Copy-Item (Join-Path $stage 'TabletUsb.exe') $image -Force
    } elseif ($k -in 'omp','claude','upgrade') {
      & ./build.cmd $image
    } elseif ($k -eq 'new') {
      & ./build.cmd new
    } else {
      & ./build.cmd
    }
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $image -PathType Leaf)) { throw "构建失败：$k" }
    if ($k -in 'omp','claude' -and !(Test-Path -LiteralPath "$image.config")) { throw "缺少 DPI 配置：$image.config" }
    Write-Host "完成 [$k] $image"
  } finally { Pop-Location }
}
