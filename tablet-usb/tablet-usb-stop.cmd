@echo off
rem Pause USB internet for this cable session. File transfer and USB debugging
rem stay enabled; unplugging the cable ends the pause.
title Tablet USB Internet - stop
setlocal
pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0tablet-usb.ps1" -Action stop
set "_code=%ERRORLEVEL%"
if not "%_code%"=="0" (
    echo Stop request failed. Exit code %_code%.
)
echo.
pause
endlocal & exit /b %_code%