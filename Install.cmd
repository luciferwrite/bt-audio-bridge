@echo off
setlocal
rem Installs BTAudioBridge from this package folder. Calls scripts\install.ps1 relative to this file.
rem Extra arguments are forwarded to the PowerShell script (e.g. -InstallDir "D:\Apps\BTAudioBridge").
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\install.ps1" %*
set "EXITCODE=%ERRORLEVEL%"
if not "%EXITCODE%"=="0" (
    echo.
    echo Install failed with exit code %EXITCODE%.
    if not defined BTAUDIO_NO_PAUSE pause
)
exit /b %EXITCODE%
