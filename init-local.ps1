#requires -Version 7.2
# 仅复制示例；已有配置、凭据和系统状态均不改。
$ErrorActionPreference = 'Stop'
foreach ($sub in 'omp-monitor','claude-monitor','CampusNetwork','omp-bridge') {
  $dir = Join-Path $PSScriptRoot $sub
  $src = Join-Path $dir 'config.example.json'
  $dst = Join-Path $dir 'config.json'
  if ($sub -eq 'CampusNetwork') { $dst = Join-Path $dir 'data/config.json' }
  if ($sub -eq 'omp-bridge') {
    $src = Join-Path $dir 'omp-bridge.example.ini'
    $dst = Join-Path $dir 'omp-bridge.ini'
  }
  if (Test-Path -LiteralPath $dst) { Write-Host "已保留 $dst"; continue }
  New-Item -ItemType Directory -Force -Path (Split-Path $dst) | Out-Null
  [IO.File]::Copy($src,$dst,$false)
  Write-Host "已复制示例：$dst，请先核对参数。"
}
