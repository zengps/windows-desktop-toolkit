@echo off
setlocal
rem Build the campus-net launcher with the .NET Framework compiler that ships
rem with Windows, so there is no SDK to install -- same approach as
rem D:\APP\upgrade-center\build.cmd.
rem
rem /codepage:65001 is required: CampusNet.cs is UTF-8 WITHOUT a BOM and holds
rem Chinese. Without the flag csc decodes it as the ANSI codepage, turns the
rem Chinese into mojibake, and still reports success -- a silent failure.

set "ROOT=%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if not exist "%CSC%" (
  echo build: cannot find the C# compiler at "%CSC%".
  exit /b 1
)

if not exist "%ROOT%bin" mkdir "%ROOT%bin"

rem A running exe keeps its image locked against writes, which fails the
rem compile outright. Windows still allows renaming a running image, so the
rem live file is moved aside and swept on a later build.
del /q "%ROOT%bin\CampusNet.exe.old-*" >nul 2>&1
if exist "%ROOT%bin\CampusNet.exe" (
  move /y "%ROOT%bin\CampusNet.exe" "%ROOT%bin\CampusNet.exe.old-%RANDOM%%RANDOM%" >nul 2>&1
)

rem Run assets\make_icon.py before this script: with no .ico the exe silently
rem ships the default icon.
set "ICONARG="
if exist "%ROOT%assets\campus-net.ico" set "ICONARG=/win32icon:"%ROOT%assets\campus-net.ico""

"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 ^
  /reference:System.dll ^
  /reference:System.Core.dll ^
  /reference:System.Drawing.dll ^
  /reference:System.Windows.Forms.dll ^
  /reference:System.Web.Extensions.dll ^
  %ICONARG% ^
  /out:"%ROOT%bin\CampusNet.exe" ^
  "%ROOT%src\CampusNet.cs" "%ROOT%..\DesktopStartup\DesktopStartup.cs" || exit /b 1

echo built: %ROOT%bin\CampusNet.exe
endlocal
