@echo off
setlocal
rem Build the exit board desktop window with the .NET Framework compiler that
rem ships with Windows, so there is no SDK to install -- same approach as
rem D:\APP\upgrade-center\build.cmd and D:\APP\CampusNetwork\build.cmd.
rem
rem /codepage:65001 is required: ExitBoard.cs is UTF-8 WITHOUT a BOM and holds
rem Chinese. Without the flag csc decodes it as the ANSI codepage, turns the
rem Chinese into mojibake, and still reports success -- a silent failure.
rem
rem /target:winexe is the whole point of this file: a GUI-subsystem binary gets
rem no console, so double-clicking it flashes nothing. The old run.cmd could not
rem avoid the flash -- cmd.exe is a console program, so Windows must allocate a
rem console for it before it can run anything, pythonw included.
rem
rem ASCII ONLY IN THIS FILE. cmd.exe reads a .cmd byte-by-byte in the console's
rem active codepage, and a UTF-8 sequence read as GBK swallows the ASCII
rem character after it, corrupting the NEXT line.

set "ROOT=%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "IMAGE=ExitBoard.exe"
if /i "%~1"=="new" (
  set "IMAGE=ExitBoard-New.exe"
) else if not "%~1"=="" (
  echo Usage: build.cmd [new]
  exit /b 2
)

if not exist "%CSC%" (
  echo build: cannot find the C# compiler at "%CSC%".
  exit /b 1
)

if not exist "%ROOT%bin" mkdir "%ROOT%bin"

rem Compile first. A failed compile must leave the installed image in place.
set "NEXT=%ROOT%bin\%IMAGE%.new-%RANDOM%%RANDOM%.exe"

rem Run assets\make_icon.py before this script: with no .ico the exe silently
rem ships the default icon.
set "ICONARG="
if exist "%ROOT%assets\exitboard.ico" set "ICONARG=/win32icon:"%ROOT%assets\exitboard.ico""

"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 ^
  /reference:System.dll ^
  /reference:System.Core.dll ^
  /reference:System.Drawing.dll ^
  /reference:System.Windows.Forms.dll ^
  /reference:System.Web.Extensions.dll ^
  %ICONARG% ^
  /out:"%NEXT%" ^
  "%ROOT%src\ExitBoard.cs" "%ROOT%src\ExitBoard.Workspace.cs" "%ROOT%src\ExitBoard.Probes.cs" "%ROOT%src\ExitBoard.NodeMarks.cs" "%ROOT%..\DesktopStartup\DesktopStartup.cs" || exit /b 1

rem Keep the previous image so running windows and rollback remain available.
set "OLD=%ROOT%bin\%IMAGE%.old-%RANDOM%%RANDOM%"
if exist "%ROOT%bin\%IMAGE%" (
  move /y "%ROOT%bin\%IMAGE%" "%OLD%" >nul || exit /b 1
)
move /y "%NEXT%" "%ROOT%bin\%IMAGE%" >nul
if errorlevel 1 (
  if exist "%OLD%" move /y "%OLD%" "%ROOT%bin\%IMAGE%" >nul
  exit /b 1
)

echo built: %ROOT%bin\%IMAGE%
endlocal
