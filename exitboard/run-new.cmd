@echo off
setlocal
cd /d "%~dp0"
set "EXITBOARD_HOME=%LOCALAPPDATA%\ExitBoard-New"
set "EXITBOARD_INSTANCE="
"D:\APP\Python\pythonw.exe" "%~dp0board.py" --serve --port 18901 --open
