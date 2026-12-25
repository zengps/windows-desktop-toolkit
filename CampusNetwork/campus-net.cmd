@echo off
setlocal
set "PYW=D:\APP\Python\pythonw.exe"
set "UI=%~dp0campus-net-ui.py"

if not exist "%PYW%" (
  echo Python runtime not found: %PYW%
  pause
  exit /b 1
)
if not exist "%UI%" (
  echo Campus Network UI not found: %UI%
  pause
  exit /b 1
)

start "Campus Network" /b "%PYW%" "%UI%"
exit /b 0
