#requires -Version 7.2
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
$root = Split-Path $PSScriptRoot -Parent
& (Join-Path $root 'build.ps1') -OutputDirectory $OutputDirectory
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$tests = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) 'EngineTests.exe'
& $csc /nologo /target:exe /codepage:65001 /utf8output /reference:System.dll /reference:System.Core.dll ('/out:' + $tests) (Join-Path $PSScriptRoot 'EngineTests.cs')
if ($LASTEXITCODE -ne 0) { throw "Test compilation failed: $LASTEXITCODE" }
& $tests (Join-Path $OutputDirectory 'TabletUsb.exe')
if ($LASTEXITCODE -ne 0) { throw "Engine regression failed: $LASTEXITCODE" }
