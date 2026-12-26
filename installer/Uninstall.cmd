@echo off
setlocal
title VPrint Router - Uninstaller
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Uninstall.ps1" %*
set "RC=%ERRORLEVEL%"
echo.
if "%RC%"=="0" (
    echo Uninstaller finished successfully ^(exit code 0^).
) else (
    echo Uninstaller failed or was cancelled ^(exit code %RC%^).
)
echo.
pause
exit /b %RC%
