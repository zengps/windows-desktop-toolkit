@echo off
setlocal
rem Open the exit board. Read-only: it cannot change the tunnel or any account.
rem
rem ASCII ONLY IN THIS FILE.
rem cmd.exe reads a .cmd byte-by-byte in the console's active codepage. A UTF-8
rem multi-byte sequence read as GBK can swallow the ASCII character after it,
rem which corrupts the NEXT line rather than the comment it sits in. That is the
rem same trap Windows batch documentation documents for .ps1 files. Verified here: a build
rem of this launcher with Chinese comments returned rc=0 and never bound the
rem port. Keep Chinese out; the page itself is where Chinese belongs.
rem
rem pythonw.exe, not python.exe, so no console window is left behind. It is a
rem GUI-subsystem binary, so cmd does not wait for it and no `start` is needed.
rem
rem A second run does not start a second server: board.py binds without
rem SO_REUSEADDR, sees the port is taken, and just opens the page again.
cd /d "%~dp0"
set "EXITBOARD_HOME="
set "EXITBOARD_INSTANCE=legacy"
"D:\APP\Python\pythonw.exe" "%~dp0board.py" --serve --open
