@echo off
setlocal
rem Uninstalls BTAudioBridge. Calls scripts\uninstall.ps1 relative to this file (the package root or
rem the install directory). Extra arguments are forwarded to the PowerShell script (e.g.
rem -InstallDir "D:\Apps\BTAudioBridge" -PurgeData).
rem
rem A package copy (Install.cmd / scripts\install.ps1 next to this file) uninstalls the default
rem install directory in this console and returns the script's exit code.
rem
rem An installed copy uninstalls its own directory. The uninstall deletes this very script, so cmd
rem could not read the rest of it afterwards; the installed copy therefore hands off to a new
rem console window (the script waits for Enter there before closing) and returns immediately.
set "BASE=%~dp0"
set "SCRIPT=%BASE%scripts\uninstall.ps1"

if not exist "%SCRIPT%" (
    echo ERROR: scripts\uninstall.ps1 was not found next to Uninstall.cmd.
    if not defined BTAUDIO_NO_PAUSE pause
    exit /b 1
)

rem Infer whether this is an installed copy: no installer files alongside, and the uninstall script
rem target is this directory (BTAUDIO_UNINSTALL_DIR is read by uninstall.ps1 when -InstallDir is
rem omitted). A package or repository copy leaves it empty and uninstalls the default directory.
set "BTAUDIO_UNINSTALL_DIR="
if not exist "%BASE%Install.cmd" if not exist "%BASE%scripts\install.ps1" set "BTAUDIO_UNINSTALL_DIR=%BASE%"

rem Leave the install directory before starting anything: a process whose current directory is the
rem install directory prevents that directory from being removed.
cd /d "%TEMP%"

if defined BTAUDIO_UNINSTALL_DIR goto :installed_copy

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" %*
set "EXITCODE=%ERRORLEVEL%"
echo.
if "%EXITCODE%"=="0" (
    echo Uninstall completed.
) else (
    echo Uninstall failed with exit code %EXITCODE%.
)
if not defined BTAUDIO_NO_PAUSE pause
exit /b %EXITCODE%

:installed_copy
set "BTAUDIO_UNINSTALL_PAUSE=1"
start "" powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" %*
if errorlevel 1 (
    echo ERROR: could not start the uninstaller in a new window.
    if not defined BTAUDIO_NO_PAUSE pause
    exit /b 1
)
echo Uninstall continues in a new window...
exit /b 0
