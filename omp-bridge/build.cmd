@echo off
setlocal
rem Build the omp bridge selector with the .NET Framework compiler that ships
rem with Windows, so there is no SDK to install -- same approach as
rem D:\APP\upgrade-center\build.cmd.
rem
rem /codepage:65001 is required: OmpBridge.cs is UTF-8 WITHOUT a BOM and holds
rem Chinese. Without the flag csc decodes it as the ANSI codepage, turns the
rem Chinese into mojibake, and still reports success -- a silent failure.
rem
rem System.Management is needed on top of the usual set: Bridge.FillProcess
rem reads Win32_Process CommandLine to tell the two builds apart by PID.
rem
rem Order: compile bin\OmpBridge.exe.new; only after that succeeds, delete the
rem old bin\OmpBridge.exe.old-*, rename the live exe to .old-<random> and move
rem the candidate to bin\OmpBridge.exe. A failed compile changes nothing.

set "ROOT=%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if not exist "%CSC%" (
  echo build: cannot find the C# compiler at "%CSC%".
  exit /b 1
)

if not exist "%ROOT%bin" mkdir "%ROOT%bin"

rem Candidate first, swap second. The compile writes bin\OmpBridge.exe.new and
rem the live exe is only touched once that succeeded, so a failed build leaves
rem bin\OmpBridge.exe and its rollback copy exactly as they were -- the logon
rem shortcut (--ensure axonhub) needs a live exe to be there.
set "LIVE=%ROOT%bin\OmpBridge.exe"
set "NEW=%ROOT%bin\OmpBridge.exe.new"
set "OLD=%ROOT%bin\OmpBridge.exe.old-%RANDOM%%RANDOM%"
if exist "%NEW%" del /q "%NEW%"
if exist "%NEW%" (
  echo build: cannot delete the stale candidate "%NEW%".
  exit /b 1
)

rem Run assets\make_icon.py before this script: with no .ico the exe silently
rem ships the default icon.
set "ICONARG="
if exist "%ROOT%assets\omp-bridge.ico" set "ICONARG=/win32icon:"%ROOT%assets\omp-bridge.ico""

"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 ^
  /reference:System.dll ^
  /reference:System.Core.dll ^
  /reference:System.Drawing.dll ^
  /reference:System.Windows.Forms.dll ^
  /reference:System.Management.dll ^
  /reference:System.Web.Extensions.dll ^
  /reference:System.Security.dll ^
  %ICONARG% ^
  /out:"%NEW%" ^
  "%ROOT%src\OmpBridge.cs" ^
  "%ROOT%src\FrontdeskControl.cs" ^
  "%ROOT%src\SessionWorkspace.cs" ^
  "%ROOT%src\GatewayWorkspace.cs" ^
  "%ROOT%..\DesktopStartup\DesktopStartup.cs"
if errorlevel 1 (
  if exist "%NEW%" del /q "%NEW%"
  echo build: compile failed; "%LIVE%" was left untouched.
  exit /b 1
)

rem A running exe keeps its image locked against writes, but Windows still
rem allows renaming it. So only now: sweep the previous rollback copies, move
rem the live exe aside as the new rollback copy, and move the candidate in.
rem If that last move fails, the rollback copy is moved back.
del /q "%ROOT%bin\OmpBridge.exe.old-*" >nul 2>&1
rem ver resets ERRORLEVEL, so each check below only sees its own move.
ver >nul
if exist "%LIVE%" (
  move /y "%LIVE%" "%OLD%" >nul
  if errorlevel 1 (
    del /q "%NEW%"
    echo build: cannot move "%LIVE%" aside; it was left in place.
    exit /b 1
  )
)
ver >nul
move /y "%NEW%" "%LIVE%" >nul
if errorlevel 1 (
  if exist "%OLD%" move /y "%OLD%" "%LIVE%" >nul
  echo build: cannot move the candidate into place; the previous exe was restored.
  exit /b 1
)

echo built: %LIVE%
endlocal
