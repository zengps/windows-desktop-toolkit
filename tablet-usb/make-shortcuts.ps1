#requires -Version 7.2
<#
    Points the single desktop entry at the tablet USB internet control page.
    Start and stop are both buttons on that page; the old stop shortcut is removed.
    This script changes desktop links only; login startup is a page setting.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0

$toolDir = $PSScriptRoot
$desktop = [Environment]::GetFolderPath('Desktop')
$targetExe = Join-Path $toolDir 'bin\TabletUsb.exe'
if (-not (Test-Path -LiteralPath $targetExe -PathType Leaf)) {
    throw 'Build and deploy bin\TabletUsb.exe before switching desktop links.'
}

# U+5E73 U+677F = tablet, U+8054 U+7F51 = networking, U+505C U+6B62 = old stop link.
# Built from code points so this script stays pure ASCII.
$tabletWord = [char]0x5E73 + [char]0x677F
$netWord = [char]0x8054 + [char]0x7F51
$stopWord = [char]0x505C + [char]0x6B62
$icon = Join-Path $toolDir 'assets\tablet-usb.ico'
if (-not (Test-Path -LiteralPath $icon -PathType Leaf)) { throw 'Missing tablet-usb.ico.' }

$entries = @(
    @{
        Name   = $tabletWord + 'USB' + $netWord + '.lnk'
        Target = $targetExe
        Args   = ''
        Icon   = $icon + ',0'
        Desc   = 'Open the USB internet control page; start, stop and login startup settings are on this page.'
    }
)

$oldStop = Join-Path $desktop ($tabletWord + 'USB' + $netWord + '-' + $stopWord + '.lnk')
if (Test-Path -LiteralPath $oldStop -PathType Leaf) {
    Remove-Item -LiteralPath $oldStop -Force
    Write-Host 'removed old stop shortcut' -ForegroundColor Yellow
}

$shell = New-Object -ComObject WScript.Shell
foreach ($entry in $entries) {
    $path = Join-Path $desktop $entry.Name
    $link = $shell.CreateShortcut($path)
    $link.TargetPath = $entry.Target
    $link.Arguments = $entry.Args
    $link.WorkingDirectory = $toolDir
    $link.IconLocation = $entry.Icon
    $link.Description = $entry.Desc
    $link.WindowStyle = 1
    $link.Save()
    Write-Host ('shortcut -> {0}' -f $entry.Target) -ForegroundColor Green
}