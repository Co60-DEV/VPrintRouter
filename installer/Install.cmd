@echo off
setlocal
title VPrint Router - Installer
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install.ps1" %*
set "RC=%ERRORLEVEL%"
echo.
if "%RC%"=="0" (
    echo Installer finished successfully ^(exit code 0^).
) else (
    echo Installer failed or was cancelled ^(exit code %RC%^).
)
echo.
pause
exit /b %RC%
