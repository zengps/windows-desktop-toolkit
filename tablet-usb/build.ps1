#requires -Version 7.2
# Build only. Defaults to a staging directory; never deploys, starts the tool,
# writes shortcuts, changes login registration or touches USB/network state.
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'build-stage'),
    [string]$StartupSource = (Join-Path $PSScriptRoot '..\DesktopStartup\DesktopStartup.cs'),
    [string]$Icon = (Join-Path $PSScriptRoot 'assets\tablet-usb.ico')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$source = Join-Path $PSScriptRoot 'Program.cs'
$view = Join-Path $PSScriptRoot 'LinkView.cs'
$manifest = Join-Path $PSScriptRoot 'app.manifest'
foreach ($required in @($csc, $source, $view, $manifest, $StartupSource)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "Required file not found: $required" }
}
$output = [IO.Path]::GetFullPath($OutputDirectory)
if ($output.TrimEnd('\', '/') -eq (Join-Path $PSScriptRoot 'bin')) {
    throw 'Build to staging first. Deploying bin\TabletUsb.exe is a separate, explicit step.'
}
New-Item -ItemType Directory -Path $output -Force | Out-Null
$target = Join-Path $output 'TabletUsb.exe'
$compilerArgs = @(
    '/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', '/codepage:65001', '/utf8output',
    ('/out:' + $target), ('/win32manifest:' + $manifest),
    '/reference:System.dll', '/reference:System.Core.dll',
    '/reference:System.Drawing.dll', '/reference:System.Windows.Forms.dll'
)
if ($Icon) {
    if (-not (Test-Path -LiteralPath $Icon -PathType Leaf)) { throw "Icon not found: $Icon" }
    $compilerArgs += '/win32icon:' + [IO.Path]::GetFullPath($Icon)
}
& $csc @compilerArgs $source $view $StartupSource
if ($LASTEXITCODE -ne 0) { throw "C# compiler failed: $LASTEXITCODE" }
Write-Host "Built $target (WinExe, asInvoker; no network or startup changes)."
