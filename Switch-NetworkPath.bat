@echo off
setlocal
cd /d "%~dp0"

echo ==============================================
echo   Network Path Manager
echo   Wi-Fi fallback + PPPoE primary, auto failover
echo ==============================================
echo.

net session >nul 2>&1
if %errorlevel%==0 (
    set "IS_ADMIN=1"
    echo Running with administrator rights in this window.
) else (
    set "IS_ADMIN=0"
    echo This manager needs administrator rights
    echo ^(it edits the dial-up phonebook entry and
    echo  adds/removes routes^), so a UAC prompt appears now.
    echo.
    echo After you accept it, the manager keeps running in a
    echo NEW window -- you can close this one.
)
echo.
echo Log file: logs\network-path.log
echo Press Ctrl+C in the manager window to stop it.
echo.
echo On exit the manager restores the phonebook switch so the
echo dial-up claims the default route again (dial-first), then
echo reconnects.
echo.

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Switch-NetworkPath.ps1" %*
set "RC=%ERRORLEVEL%"

echo.
if "%IS_ADMIN%"=="1" (
    echo Manager exited with code %RC%.
) else (
    if "%RC%"=="0" (
        echo If a UAC prompt was accepted, the manager is now running
        echo in its own window.
    ) else (
        echo Launch failed or UAC prompt was declined ^(exit code %RC%^).
        echo Nothing was changed.
    )
)
echo.
pause
exit /b %RC%
