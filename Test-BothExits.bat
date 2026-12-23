@echo off
setlocal
cd /d "%~dp0"

echo ==============================================
echo   Both-Exit Compare Test
echo   Tests the dial-up exit AND the Wi-Fi exit
echo ==============================================
echo.

net session >nul 2>&1
if "%ERRORLEVEL%"=="0" (
    echo Running with administrator rights in this window.
) else (
    echo Needs administrator rights ^(it adds and removes
    echo /32 host routes to pin the probe to one exit at a
    echo time^), so a UAC prompt will appear now.
    echo.
    echo After you accept it, the test runs in an elevated
    echo window; press Enter there to test both exits, or
    echo type q and Enter to quit.
)
echo.
echo Results are also appended to logs\exit-compare.log
echo.

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Test-BothExits.ps1" %*
set "CODE=%ERRORLEVEL%"

echo.
if "%CODE%"=="0" (
    echo Both-Exit Compare Test finished.
) else (
    echo Both-Exit Compare Test exited with code %CODE%.
)
echo.
pause
exit /b %CODE%
