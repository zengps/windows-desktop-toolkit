@echo off
setlocal
chcp 65001 >nul

set "MONITOR_DIR=%~dp0"
set "RESCUE_DIR=D:\APP\claude-rescue"
set "RESCUE_LAUNCHER=%RESCUE_DIR%\launch-claude-rescue.cmd"

if not exist "%MONITOR_DIR%launch-hidden.vbs" (
  echo Claude monitor launcher not found: %MONITOR_DIR%launch-hidden.vbs
  pause
  exit /b 1
)

if not exist "%RESCUE_LAUNCHER%" (
  echo Claude Rescue launcher not found: %RESCUE_LAUNCHER%
  pause
  exit /b 1
)

rem Ensure the LLM monitor is running once, then open the interactive session manager.
rem IMPORTANT: start it through the scheduled task (RunLevel=Highest), never via
rem wscript here. This .cmd runs at NORMAL privilege, and a normal-privilege monitor
rem (a) cannot AttachConsole to the elevated Claude sessions, and (b) cannot see the
rem elevated monitor's CommandLine, so it wrongly believes none is running, steals the
rem lock file and ends up as a duplicate second instance (happened 2026-07-28 10:22).
rem schtasks /run is a no-op-ish if one is already running: the new instance sees the
rem lock, finds a live same-privilege monitor, and exits by itself.
schtasks /run /tn "ClaudeMonitorLLM AutoStart" >nul 2>&1
if errorlevel 1 (
  echo [warn] Could not start monitor via scheduled task "ClaudeMonitorLLM AutoStart".
  echo        Check the existing task enabled state and permissions. Continuing to rescue UI...
)
ping.exe -n 2 127.0.0.1 >nul

call "%RESCUE_LAUNCHER%"
endlocal
