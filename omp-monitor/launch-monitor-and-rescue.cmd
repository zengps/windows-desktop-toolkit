@echo off
setlocal
chcp 65001 >nul

set "APP_DIR=%~dp0"

if not exist "%APP_DIR%launch-hidden.vbs" (
  echo omp-monitor launcher not found: %APP_DIR%launch-hidden.vbs
  pause
  exit /b 1
)

rem Unlike claude-monitor this does NOT need a scheduled task for elevation.
rem Claude Code sessions run elevated here, so a normal-privilege monitor is
rem blocked by UIPI from AttachConsole-ing them. omp sessions run as the plain
rem user (verified 2026-08-25: a non-elevated shell attached to omp pids 33076
rem and 43632 successfully), so a normal-privilege monitor is enough.
rem If omp is ever started elevated, monitor.log will fill with
rem "screen-unreadable: AttachConsole failed" -- that is the signal to move this
rem to a RunLevel=Highest scheduled task the way claude-monitor did.
rem
rem Starting a second instance is safe: it sees monitor.lock, finds the live
rem monitor and exits on its own.
wscript.exe "%APP_DIR%launch-hidden.vbs"

ping.exe -n 2 127.0.0.1 >nul

rem Then the read-only session viewer, in this window.
"C:\Program Files\nodejs\node.exe" "%APP_DIR%sessions.js"
endlocal
