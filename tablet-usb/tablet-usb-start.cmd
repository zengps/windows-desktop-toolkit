@echo off
rem Repair the tablet's USB internet over CDC-NCM without changing its USB
rem mode. File transfer and USB debugging stay enabled on the same cable.
title Tablet USB Internet - repair
setlocal
pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0tablet-usb.ps1" -Action repair
set "_code=%ERRORLEVEL%"
echo.
if not "%_code%"=="0" (
    echo USB internet still needs attention. Exit code %_code%.
) else (
    echo USB internet is up.
)
echo.
pause
endlocal & exit /b %_code%