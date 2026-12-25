@echo off
setlocal
chcp 65001 >nul
set "NODE=C:\Program Files\nodejs\node.exe"
set "DIR=%~dp0"
set FAILED=0

echo ============================================================
echo  1/5  decisions - predicates against real captured screens
echo ============================================================
"%NODE%" "%DIR%test-decisions.js" || set FAILED=1

echo.
echo ============================================================
echo  2/5  integration - gate ORDER and every safety valve
echo ============================================================
"%NODE%" "%DIR%test-integration.js" || set FAILED=1

echo.
echo ============================================================
echo  3/5  e2e send - real Win32 injection into a real console
echo ============================================================
"%NODE%" "%DIR%test-e2e-send.js" || set FAILED=1

echo.
echo ============================================================
echo  4/5  live rescue - the real error, end to end
echo ============================================================
"%NODE%" "%DIR%test-live-rescue.js" || set FAILED=1

echo.
echo ============================================================
echo  5/5  Orca ACP - offline identity, gate order and receipt tests
echo ============================================================
"%NODE%" "%DIR%test-orca.js" || set FAILED=1

echo.
if %FAILED%==0 (
  echo ALL SUITES PASSED
) else (
  echo SOME SUITES FAILED - see the output above
)
exit /b %FAILED%
