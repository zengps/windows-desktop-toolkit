@echo off
setlocal
rem Build the Upgrade Center GUI. Uses the .NET Framework compiler that ships with
rem Windows, so there is no SDK or toolchain to install -- same approach as
rem Windows desktop builds.
rem
rem /codepage:65001 is required: UpgradeCenter.cs contains Chinese and is stored as
rem UTF-8 WITHOUT a BOM, which csc would otherwise decode as the ANSI codepage and
rem turn into mojibake.

set "ROOT=%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "OUTPUT=%ROOT%bin\UpgradeCenter.exe"
if not "%~1"=="" set "OUTPUT=%~f1"

if not exist "%CSC%" (
  echo build: cannot find the C# compiler at "%CSC%".
  exit /b 1
)

for %%I in ("%OUTPUT%") do if not exist "%%~dpI" mkdir "%%~dpI"

rem A running exe keeps its image locked against writes, which fails the compile
rem outright. Windows still allows renaming a running image, so the live file is
rem moved aside and swept on a later build once nothing holds it open.
if "%~1"=="" (
  del /q "%ROOT%bin\UpgradeCenter.exe.old-*" >nul 2>&1
  if exist "%ROOT%bin\UpgradeCenter.exe" (
    move /y "%ROOT%bin\UpgradeCenter.exe" "%ROOT%bin\UpgradeCenter.exe.old-%RANDOM%%RANDOM%" >nul 2>&1
  )
)

set "ICONARG="
if exist "%ROOT%assets\upgrade-center.ico" set "ICONARG=/win32icon:"%ROOT%assets\upgrade-center.ico""
set "MANIFESTARG="
if exist "%ROOT%UpgradeCenter.manifest" set "MANIFESTARG=/win32manifest:"%ROOT%UpgradeCenter.manifest""
rem Embed a separate logo per target; the GUI never has to open installed apps or their shortcuts.
setlocal EnableDelayedExpansion
set "CARDICONS="
for %%I in ("%ROOT%assets\targets\*.png") do set CARDICONS=!CARDICONS! /resource:"%%~fI",UpgradeCenter.Icons.%%~nxI

"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 ^
  /reference:System.dll ^
  /reference:System.Core.dll ^
  /reference:Microsoft.CSharp.dll ^
  /reference:System.Xml.dll ^
  /reference:System.Xml.Linq.dll ^
  /reference:System.Drawing.dll ^
  /reference:System.Windows.Forms.dll ^
  %ICONARG% ^
  %MANIFESTARG% ^
  !CARDICONS! ^
  /out:"%OUTPUT%" ^
  "%ROOT%src\UpgradeCenter.cs" ^
  "%ROOT%src\UpdateSchedule.cs" ^
  "%ROOT%..\DesktopStartup\DesktopStartup.cs" || exit /b 1

echo built: %OUTPUT%
endlocal
