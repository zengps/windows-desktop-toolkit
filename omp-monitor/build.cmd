@echo off
setlocal
rem Build the WinForms control page; only explicit --launch allocates a TUI console.
rem UTF-8 source must be decoded with /codepage:65001.
rem An optional first argument selects the staged output file. Never rename/replace a live exe.
set "ROOT=%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "HELPER=%ROOT%..\DesktopStartup\DesktopStartup.cs"
set "PAGE=%ROOT%..\DesktopStartup\MonitorPage.cs"
set "OUTPUT=%ROOT%bin\OmpMonitor.pending.exe"
if not "%~1"=="" set "OUTPUT=%~f1"
if not exist "%CSC%" (
  echo build: cannot find the C# compiler at "%CSC%".
  exit /b 1
)
if not exist "%HELPER%" (
  echo build: cannot find the shared startup helper at "%HELPER%".
  exit /b 1
)
if not exist "%PAGE%" (
  echo build: cannot find the shared monitor page at "%PAGE%".
  exit /b 1
)
for %%I in ("%OUTPUT%") do if not exist "%%~dpI" mkdir "%%~dpI"
set "ICONARG="
if exist "%ROOT%assets\omp-monitor.ico" set "ICONARG=/win32icon:"%ROOT%assets\omp-monitor.ico""
"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 ^
  /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll ^
  /reference:System.Windows.Forms.dll /reference:System.Management.dll ^
  /reference:System.Web.Extensions.dll ^
  %ICONARG% /win32manifest:"%ROOT%..\DesktopStartup\MonitorControlPage.manifest" /out:"%OUTPUT%" ^
  "%ROOT%src\OmpMonitor.cs" "%ROOT%src\OmpWorkspace.cs" "%HELPER%" "%PAGE%" || exit /b 1
copy /y "%ROOT%..\DesktopStartup\MonitorControlPage.exe.config" "%OUTPUT%.config" >nul || exit /b 1
echo built staged control page: %OUTPUT%
echo Deploy both the executable and its .exe.config to bin using the final basename.
echo Opening the new control page does not start or stop the monitor.
endlocal
