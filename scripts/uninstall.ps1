[CmdletBinding()]
param(
    [string]$InstallDir,
    [switch]$NoShortcuts,
    [switch]$NoStartup,
    [switch]$PurgeData,
    [string]$DataDir
)

# Uninstalls BTAudioBridge:
#   1. asks any running BTAudioBridge instance in this session to exit via `--exit` and waits for the
#      process to disappear (the helper's exit code alone is not enough: the app releases its
#      single-instance mutex just before shutting down); a timeout is a clear error, never a kill;
#   2. removes the Start Menu and Desktop shortcuts (蓝牙声桥.lnk);
#   3. removes HKCU\Software\Microsoft\Windows\CurrentVersion\Run\BTAudioBridge and the
#      StartupApproved\Run\BTAudioBridge value;
#   4. removes the install directory;
#   5. keeps %APPDATA%\BTAudioBridge (settings.json, app.log) unless -PurgeData is given.
#
# Target safety (checked before any side effect: no process stop, shortcut, registry, directory or data
# change happens when a check fails):
#   * The target must be absent or a directory; an existing file at the same path is rejected.
#   * The target must not be a protected root (drive root, Windows/user profile/AppData root, ...).
#   * If the target directory exists it must look like an install (see markers below), never a source
#     checkout or a package folder (Install.cmd / scripts\install.ps1 / BTAudioBridge.slnx present).
#   * -PurgeData only deletes the default %APPDATA%\BTAudioBridge, or an explicit -DataDir that is
#     clearly app data: settings.json plus app.log/app.log.1, or a leaf named BTAudioBridge containing
#     at least one of them.
#
# Install directory inference: an explicit -InstallDir wins; otherwise
# BTAUDIO_UNINSTALL_DIR (set by the installed Uninstall.cmd, which hands off to a new window because
# the uninstall deletes the very script that is running); otherwise the parent of the scripts folder
# when this is an installed copy (<install>\scripts\uninstall.ps1 with BTAudioBridge.exe and without
# Install.cmd/scripts\install.ps1); otherwise %LOCALAPPDATA%\Programs\BTAudioBridge (package or
# repository copy). When invoking the script directly, run it from outside the install directory: on
# Windows a directory that is a process's current directory cannot be removed. Uninstall.cmd changes
# to %TEMP% before calling this script for that reason.
#
# When started by the installed Uninstall.cmd (BTAUDIO_UNINSTALL_PAUSE=1), the script waits for Enter
# before closing so the new console window stays readable; BTAUDIO_NO_PAUSE=1 disables that wait (and
# the pauses in the .cmd wrappers) for automated runs.
#
# Testing switches (not needed for normal use; see README "脚本测试开关"):
#   -InstallDir <path>  uninstall this directory instead of the inferred/default one
#   -NoShortcuts        skip shortcut cleanup
#   -NoStartup          skip HKCU Run / StartupApproved cleanup
#   -DataDir <path>     use another data directory for the retention/-PurgeData logic (default
#                       %APPDATA%\BTAudioBridge); with -PurgeData it must look like app data
#   -PurgeData          also delete the data directory (settings and logs); default is to keep it
#
# The file must stay UTF-8 with BOM: Windows PowerShell 5.1 reads BOM-less scripts as ANSI and would
# mis-decode the Chinese literals (shortcut name and messages).

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Handle native command exit codes explicitly instead of relying on host preferences.
$PSNativeCommandUseErrorActionPreference = $false

$script:Errors = New-Object System.Collections.Generic.List[string]
$script:Warnings = New-Object System.Collections.Generic.List[string]

$ShortcutName = '蓝牙声桥.lnk'
$RunKeyPath = 'Software\Microsoft\Windows\CurrentVersion\Run'
$ApprovedKeyPath = 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
$RunValueName = 'BTAudioBridge'

function Write-Step {
    param([string]$Message)
    Write-Host "[uninstall] $Message"
}

function Add-Warning {
    param([string]$Message)
    $script:Warnings.Add($Message)
    Write-Host "[uninstall] WARNING: $Message"
}

function Add-Error {
    param([string]$Message)
    $script:Errors.Add($Message)
    [Console]::Error.WriteLine("[uninstall] ERROR: $Message")
}

function Wait-ForWindowClose {
    if ($env:BTAUDIO_UNINSTALL_PAUSE -eq '1' -and $env:BTAUDIO_NO_PAUSE -ne '1') {
        try {
            Write-Host ''
            Write-Host '[uninstall] 按 Enter 键关闭此窗口...'
            [void][Console]::ReadLine()
        }
        catch {
            # The console may be gone (for example output redirected to a file); closing is fine.
        }
    }
}

function Exit-Uninstall {
    param([int]$Code)
    Wait-ForWindowClose
    exit $Code
}

function Fail {
    param([string]$Message)
    [Console]::Error.WriteLine("[uninstall] ERROR: $Message")
    Wait-ForWindowClose
    exit 1
}

function Get-FullPath {
    param([string]$Path)
    if ([string]::IsNullOrWhiteSpace($Path)) {
        return $null
    }

    $expanded = [Environment]::ExpandEnvironmentVariables($Path.Trim())
    $full = [System.IO.Path]::GetFullPath($expanded)
    if ($full.Length -gt 3) {
        $full = $full.TrimEnd([char]'\')
    }

    return $full
}

function Get-DefaultInstallDir {
    $localAppData = [Environment]::GetFolderPath('LocalApplicationData')
    if ([string]::IsNullOrWhiteSpace($localAppData)) {
        $localAppData = $env:LOCALAPPDATA
    }

    if ([string]::IsNullOrWhiteSpace($localAppData)) {
        return $null
    }

    return (Join-Path $localAppData 'Programs\BTAudioBridge')
}

function Get-DefaultDataDir {
    $appData = [Environment]::GetFolderPath('ApplicationData')
    if ([string]::IsNullOrWhiteSpace($appData)) {
        $appData = $env:APPDATA
    }

    if ([string]::IsNullOrWhiteSpace($appData)) {
        return $null
    }

    return (Join-Path $appData 'BTAudioBridge')
}

# True when a directory clearly looks like BTAudioBridge's data folder. Used only as a guard for the
# -DataDir testing switch with -PurgeData so a mistyped path cannot be deleted recursively: the
# default %APPDATA%\BTAudioBridge path is trusted by construction (subject to the protected-root and
# install-dir equality checks). A custom directory must contain settings.json plus app.log/app.log.1,
# or be named BTAudioBridge and contain at least one of those files.
function Test-AppDataDirectory {
    param([string]$Path)

    if (-not (Test-Path -LiteralPath $Path -PathType Container)) {
        return $false
    }

    $hasSettings = Test-Path -LiteralPath (Join-Path $Path 'settings.json') -PathType Leaf
    $hasLog = (Test-Path -LiteralPath (Join-Path $Path 'app.log') -PathType Leaf) -or
        (Test-Path -LiteralPath (Join-Path $Path 'app.log.1') -PathType Leaf)
    if ($hasSettings -and $hasLog) {
        return $true
    }

    return ((Split-Path -Leaf $Path) -ieq 'BTAudioBridge') -and ($hasSettings -or $hasLog)
}

# Refuses targets that must never be deleted as a whole (drive roots, Windows/user profile folders,
# Program Files, AppData roots). Returns $null when acceptable, otherwise a short Chinese reason.
function Test-SafeTargetRoot {
    param([string]$FullPath)

    $trimmed = $FullPath.TrimEnd([char]'\')
    if ($trimmed -match '^[A-Za-z]:$') {
        return '驱动器根目录'
    }

    $pathRoot = [System.IO.Path]::GetPathRoot($FullPath).TrimEnd([char]'\')
    if ($trimmed -ieq $pathRoot) {
        return '驱动器根目录'
    }

    $protected = @(
        $env:WINDIR,
        $env:ProgramFiles,
        ${env:ProgramFiles(x86)},
        $env:ProgramData,
        $env:LOCALAPPDATA,
        $env:APPDATA,
        $env:USERPROFILE,
        [Environment]::GetFolderPath('Windows'),
        [Environment]::GetFolderPath('ProgramFiles'),
        [Environment]::GetFolderPath('ProgramFilesX86'),
        [Environment]::GetFolderPath('ApplicationData'),
        [Environment]::GetFolderPath('LocalApplicationData'),
        [Environment]::GetFolderPath('UserProfile'),
        [Environment]::GetFolderPath('Desktop'),
        [Environment]::GetFolderPath('Programs'),
        [Environment]::GetFolderPath('StartMenu')
    )

    foreach ($candidate in $protected) {
        if ([string]::IsNullOrWhiteSpace($candidate)) {
            continue
        }

        $resolved = Get-FullPath $candidate
        if ($null -ne $resolved -and $trimmed -ieq $resolved) {
            return "受保护的系统/用户目录（$candidate）"
        }
    }

    return $null
}

function Get-ShortcutPaths {
    $programs = [Environment]::GetFolderPath('Programs')
    $desktop = [Environment]::GetFolderPath('Desktop')
    $startMenuPath = $null
    if (-not [string]::IsNullOrWhiteSpace($programs)) {
        $startMenuPath = Join-Path $programs $ShortcutName
    }

    $desktopPath = $null
    if (-not [string]::IsNullOrWhiteSpace($desktop)) {
        $desktopPath = Join-Path $desktop $ShortcutName
    }

    return [pscustomobject]@{ StartMenu = $startMenuPath; Desktop = $desktopPath }
}

# ---------------------------------------------------------------------
# Process handling (shared contract with install.ps1: wait for the app process to disappear, never
# force-kill it; a timeout is a clear failure)
# ---------------------------------------------------------------------

function Get-AppProcesses {
    $currentSession = (Get-Process -Id $PID).SessionId
    $all = @(Get-Process -Name 'BTAudioBridge' -ErrorAction SilentlyContinue)
    $result = New-Object System.Collections.Generic.List[object]
    foreach ($process in $all) {
        try {
            if ($process.SessionId -eq $currentSession) {
                $result.Add($process)
            }
        }
        catch {
            # The process exited between enumeration and inspection; ignore it.
        }
    }

    return $result.ToArray()
}

function Get-ProcessPathSafe {
    param([System.Diagnostics.Process]$Process)

    try {
        $path = $Process.Path
        if (-not [string]::IsNullOrWhiteSpace($path)) {
            return $path
        }
    }
    catch {
        # The process may have exited or be inaccessible; fall back to "unknown".
    }

    return $null
}

function Invoke-ExitHelper {
    param([string]$HelperExe, [int]$TimeoutMs = 15000)

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $HelperExe
    $psi.Arguments = '--exit'
    $psi.UseShellExecute = $false
    $psi.WorkingDirectory = Split-Path -Parent $HelperExe

    $process = $null
    try {
        $process = [System.Diagnostics.Process]::Start($psi)
        $exited = $process.WaitForExit($TimeoutMs)
        $code = $null
        if ($exited) {
            $code = $process.ExitCode
        }

        return [pscustomobject]@{ Exited = $exited; ExitCode = $code; Error = $null }
    }
    catch {
        return [pscustomobject]@{ Exited = $false; ExitCode = $null; Error = $_.Exception.Message }
    }
    finally {
        if ($null -ne $process) {
            try {
                if (-not $process.HasExited) {
                    $process.Kill()
                }
            }
            catch {
                # Best-effort: the helper is our own short-lived --exit process.
            }

            try {
                $process.Dispose()
            }
            catch {
                # Best-effort.
            }
        }
    }
}

# Stops every BTAudioBridge process in this session via --exit and waits until none remain. Returns
# $true when the app is gone (or was not running); on timeout reports the remaining PIDs, does not
# kill anything and returns $false.
function Stop-RunningApp {
    param(
        [string]$InstalledExe,
        [string]$FallbackExe
    )

    $running = @(Get-AppProcesses)
    if ($running.Count -eq 0) {
        Write-Step '未发现运行中的 BTAudioBridge 进程。'
        return $true
    }

    $ids = ($running | ForEach-Object { $_.Id }) -join ', '
    $paths = @($running | ForEach-Object {
            $processPath = Get-ProcessPathSafe -Process $_
            if ($null -ne $processPath) { $processPath } else { '(路径未知)' }
        }) -join '; '
    Write-Step "发现运行中的 BTAudioBridge 进程（PID $ids）：$paths"
    Write-Step '发送 --exit 并等待进程退出 ...'

    $helper = $null
    if (-not [string]::IsNullOrWhiteSpace($InstalledExe) -and (Test-Path -LiteralPath $InstalledExe -PathType Leaf)) {
        $helper = $InstalledExe
    }

    if ($null -eq $helper -and -not [string]::IsNullOrWhiteSpace($FallbackExe) -and (Test-Path -LiteralPath $FallbackExe -PathType Leaf)) {
        $helper = $FallbackExe
    }

    if ($null -eq $helper) {
        foreach ($process in $running) {
            $processPath = Get-ProcessPathSafe -Process $process
            if ($null -ne $processPath -and (Test-Path -LiteralPath $processPath -PathType Leaf)) {
                $helper = $processPath
                break
            }
        }
    }

    if ($null -eq $helper) {
        Add-Error "无法停止正在运行的 BTAudioBridge（PID $ids）：找不到可用于发送 --exit 的可执行文件。请先从托盘菜单退出，然后重新运行卸载。"
        return $false
    }

    Write-Step "退出助手：$helper --exit"
    $helperResult = Invoke-ExitHelper -HelperExe $helper -TimeoutMs 15000
    if ($null -ne $helperResult.Error) {
        Add-Warning "运行 --exit 助手失败：$($helperResult.Error)（继续等待应用进程退出）"
    }
    elseif (-not $helperResult.Exited) {
        Add-Warning '--exit 助手在 15 秒内没有退出（已终止助手进程）；继续等待应用进程退出。'
    }
    elseif ($helperResult.ExitCode -ne 0) {
        Add-Warning "--exit 助手返回退出码 $($helperResult.ExitCode)（2 表示等待运行中的实例退出超时）；继续等待应用进程退出。"
    }

    $deadline = (Get-Date).AddSeconds(15)
    $remaining = @(Get-AppProcesses)
    while ($remaining.Count -gt 0 -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 200
        $remaining = @(Get-AppProcesses)
    }

    if ($remaining.Count -gt 0) {
        $remainingIds = ($remaining | ForEach-Object { $_.Id }) -join ', '
        Add-Error "等待 BTAudioBridge 退出超时：进程仍在运行（PID $remainingIds）。没有强制结束进程；请从托盘菜单退出后重新运行卸载。"
        return $false
    }

    Write-Step 'BTAudioBridge 已退出，进程已全部消失。'
    return $true
}

# Deletes a value under HKCU. A missing key/value is success (Removed = $false, Error = $null); access
# or delete failures return the exception message so uninstall can report them instead of silently
# leaving a stale startup entry behind.
function Remove-RegistryValue {
    param([string]$SubKey, [string]$Name)

    $key = $null
    try {
        $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($SubKey, $true)
        if ($null -eq $key) {
            return [pscustomobject]@{ Removed = $false; Error = $null }
        }

        try {
            $value = $key.GetValue($Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            if ($null -eq $value) {
                return [pscustomobject]@{ Removed = $false; Error = $null }
            }

            $key.DeleteValue($Name, $false)
            return [pscustomobject]@{ Removed = $true; Error = $null }
        }
        finally {
            $key.Dispose()
        }
    }
    catch {
        return [pscustomobject]@{ Removed = $false; Error = $_.Exception.Message }
    }
}

# ---------------------------------------------------------------------
# Main
# ---------------------------------------------------------------------

$scriptDir = $PSScriptRoot
$defaultInstallDir = Get-DefaultInstallDir
$resolvedInstallDir = $null
$inferredFromScript = $false

if (-not [string]::IsNullOrWhiteSpace($InstallDir)) {
    $resolvedInstallDir = Get-FullPath $InstallDir
}
elseif (-not [string]::IsNullOrWhiteSpace($env:BTAUDIO_UNINSTALL_DIR)) {
    # Set by the installed Uninstall.cmd before it hands off to a new window; an explicit -InstallDir
    # still wins.
    $resolvedInstallDir = Get-FullPath $env:BTAUDIO_UNINSTALL_DIR
}
else {
    $candidate = Get-FullPath (Split-Path -Parent $scriptDir)
    $isInstalledCopy = $false
    if ($null -ne $candidate) {
        $isInstalledCopy =
            (Test-Path -LiteralPath (Join-Path $candidate 'BTAudioBridge.exe') -PathType Leaf) -and
            -not (Test-Path -LiteralPath (Join-Path $candidate 'Install.cmd') -PathType Leaf) -and
            -not (Test-Path -LiteralPath (Join-Path $candidate 'scripts\install.ps1') -PathType Leaf)
    }

    if ($isInstalledCopy) {
        $resolvedInstallDir = $candidate
        $inferredFromScript = $true
    }
    elseif (-not [string]::IsNullOrWhiteSpace($defaultInstallDir)) {
        $resolvedInstallDir = Get-FullPath $defaultInstallDir
    }
    else {
        Fail '无法确定安装目录：LOCALAPPDATA 为空，且未指定 -InstallDir。'
    }
}

if ([string]::IsNullOrWhiteSpace($resolvedInstallDir)) {
    Fail '安装目录为空。请检查 -InstallDir，或确认 LOCALAPPDATA 已设置。'
}

$safety = Test-SafeTargetRoot -FullPath $resolvedInstallDir
if ($null -ne $safety) {
    Fail "拒绝卸载 $resolvedInstallDir：$safety。"
}

# An existing file at the target path is never a valid install directory. Reject it here, before
# stopping the app or touching shortcuts, HKCU values, the directory or user data.
$installPathExists = Test-Path -LiteralPath $resolvedInstallDir
if ($installPathExists -and -not (Test-Path -LiteralPath $resolvedInstallDir -PathType Container)) {
    Fail "卸载目标路径存在但不是文件夹：$resolvedInstallDir。它不是 BTAudioBridge 安装目录；未删除任何内容，也未改动快捷方式、开机自启或用户数据。"
}

$installExists = $installPathExists
if ($installExists) {
    # Only delete a directory that actually looks like an install. This prevents an accidental or
    # mistyped -InstallDir (a drive folder, the repository, the .tools folder, a package folder) from
    # being removed recursively.
    $installMarkers = @(
        'BTAudioBridge.exe',
        'BTAudioBridge.dll',
        'BTAudioBridge.runtimeconfig.json',
        'Uninstall.cmd',
        'scripts\uninstall.ps1'
    )
    $looksInstalled = $false
    foreach ($marker in $installMarkers) {
        if (Test-Path -LiteralPath (Join-Path $resolvedInstallDir $marker) -PathType Leaf) {
            $looksInstalled = $true
            break
        }
    }

    if (-not $looksInstalled) {
        Fail "目录 $resolvedInstallDir 看起来不是 BTAudioBridge 安装目录（未找到 BTAudioBridge.exe、Uninstall.cmd 等文件）；未删除任何内容。若确认要删除，请手动删除该目录。"
    }

    if ((Test-Path -LiteralPath (Join-Path $resolvedInstallDir 'Install.cmd') -PathType Leaf) -or
        (Test-Path -LiteralPath (Join-Path $resolvedInstallDir 'scripts\install.ps1') -PathType Leaf) -or
        (Test-Path -LiteralPath (Join-Path $resolvedInstallDir 'BTAudioBridge.slnx') -PathType Leaf)) {
        Fail "目录 $resolvedInstallDir 看起来是发布包或源码仓库，不是安装目录；未删除任何内容。请省略 -InstallDir 以卸载默认安装目录，或指定实际的安装目录。"
    }
}

Write-Host ''
Write-Step '=== 蓝牙声桥（BTAudioBridge）卸载 ==='
Write-Step "安装目录：$resolvedInstallDir"
if ($inferredFromScript) {
    Write-Step '（根据卸载脚本所在位置推断安装目录）'
}
elseif ([string]::IsNullOrWhiteSpace($InstallDir) -and -not [string]::IsNullOrWhiteSpace($env:BTAUDIO_UNINSTALL_DIR)) {
    Write-Step '（Uninstall.cmd 指定的安装目录）'
}
elseif ([string]::IsNullOrWhiteSpace($InstallDir) -and -not [string]::IsNullOrWhiteSpace($defaultInstallDir)) {
    Write-Step '（默认安装目录：%LOCALAPPDATA%\Programs\BTAudioBridge）'
}

# 1. Stop the app via --exit and wait for the process to disappear before deleting anything.
$installExe = Join-Path $resolvedInstallDir 'BTAudioBridge.exe'
if (-not (Stop-RunningApp -InstalledExe $installExe -FallbackExe '')) {
    Exit-Uninstall -Code 1
}

# 2. Shortcuts.
if ($NoShortcuts) {
    Write-Step '跳过快捷方式清理（-NoShortcuts）。'
}
else {
    $shortcutPaths = Get-ShortcutPaths

    if ($null -eq $shortcutPaths.StartMenu) {
        Add-Warning '无法确定开始菜单目录，未检查开始菜单快捷方式。'
    }
    elseif (Test-Path -LiteralPath $shortcutPaths.StartMenu -PathType Leaf) {
        try {
            Remove-Item -LiteralPath $shortcutPaths.StartMenu -Force -ErrorAction Stop
            Write-Step "已删除开始菜单快捷方式：$($shortcutPaths.StartMenu)"
        }
        catch {
            Add-Error "删除开始菜单快捷方式失败（$($shortcutPaths.StartMenu)）：$($_.Exception.Message)"
        }
    }
    else {
        Write-Step "开始菜单快捷方式不存在（无需删除）：$($shortcutPaths.StartMenu)"
    }

    if ($null -eq $shortcutPaths.Desktop) {
        Add-Warning '无法确定桌面目录，未检查桌面快捷方式。'
    }
    elseif (Test-Path -LiteralPath $shortcutPaths.Desktop -PathType Leaf) {
        try {
            Remove-Item -LiteralPath $shortcutPaths.Desktop -Force -ErrorAction Stop
            Write-Step "已删除桌面快捷方式：$($shortcutPaths.Desktop)"
        }
        catch {
            Add-Error "删除桌面快捷方式失败（$($shortcutPaths.Desktop)）：$($_.Exception.Message)"
        }
    }
    else {
        Write-Step "桌面快捷方式不存在（无需删除）：$($shortcutPaths.Desktop)"
    }
}

# 3. HKCU startup registration: Run value and the StartupApproved\Run value (Task Manager/Startup Apps).
if ($NoStartup) {
    Write-Step '跳过开机自启注册表清理（-NoStartup）。'
}
else {
    $runResult = Remove-RegistryValue -SubKey $RunKeyPath -Name $RunValueName
    if ($null -ne $runResult.Error) {
        Add-Error "删除 HKCU Run 值 BTAudioBridge 失败：$($runResult.Error)"
    }
    elseif ($runResult.Removed) {
        Write-Step '已删除 HKCU Run 值 BTAudioBridge。'
    }
    else {
        Write-Step 'HKCU Run 值 BTAudioBridge 不存在（无需删除）。'
    }

    $approvedResult = Remove-RegistryValue -SubKey $ApprovedKeyPath -Name $RunValueName
    if ($null -ne $approvedResult.Error) {
        Add-Error "删除 StartupApproved\Run 值 BTAudioBridge 失败：$($approvedResult.Error)"
    }
    elseif ($approvedResult.Removed) {
        Write-Step '已删除 StartupApproved\Run 值 BTAudioBridge。'
    }
    else {
        Write-Step 'StartupApproved\Run 值 BTAudioBridge 不存在（无需删除）。'
    }
}

# 4. Install directory. Run from outside it: Uninstall.cmd switches to %TEMP% first; a direct caller
#    that is inside the install directory may still hold it open as its current directory, which is
#    reported as a clear error instead of being hidden.
if (-not (Test-Path -LiteralPath $resolvedInstallDir)) {
    Write-Step "安装目录不存在（可能已卸载）：$resolvedInstallDir"
}
else {
    $currentLocation = (Get-Location).Path
    $installPrefix = $resolvedInstallDir.TrimEnd([char]'\') + '\'
    if ($currentLocation -ieq $resolvedInstallDir -or $currentLocation.StartsWith($installPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        Set-Location -LiteralPath ([System.IO.Path]::GetTempPath())
        Write-Step '当前目录位于安装目录内，已切换到临时目录以执行删除。'
    }

    $removeError = $null
    try {
        Remove-Item -LiteralPath $resolvedInstallDir -Recurse -Force -ErrorAction Stop
    }
    catch {
        $removeError = $_.Exception.Message
        Start-Sleep -Milliseconds 500
        try {
            Remove-Item -LiteralPath $resolvedInstallDir -Recurse -Force -ErrorAction Stop
            $removeError = $null
        }
        catch {
            $removeError = $_.Exception.Message
        }
    }

    if (Test-Path -LiteralPath $resolvedInstallDir) {
        Add-Error "删除安装目录失败（$resolvedInstallDir）：$removeError。请关闭占用该目录的程序或资源管理器窗口，并在安装目录之外重新运行卸载（或使用 Uninstall.cmd）。"
    }
    else {
        Write-Step "已删除安装目录：$resolvedInstallDir"
    }
}

# 5. User data: keep %APPDATA%\BTAudioBridge (settings.json, app.log) unless -PurgeData is given.
$defaultDataDir = Get-DefaultDataDir
$resolvedDataDir = $null
$explicitDataDir = $false
if (-not [string]::IsNullOrWhiteSpace($DataDir)) {
    $resolvedDataDir = Get-FullPath $DataDir
    $explicitDataDir = $true
}
elseif (-not [string]::IsNullOrWhiteSpace($defaultDataDir)) {
    $resolvedDataDir = Get-FullPath $defaultDataDir
}

if ($null -eq $resolvedDataDir) {
    if ($PurgeData) {
        Add-Error '无法确定设置和日志目录，未执行 -PurgeData；请手动删除 %APPDATA%\BTAudioBridge。'
    }
    else {
        Add-Warning '无法确定设置和日志目录（APPDATA 为空），未检查用户数据。'
    }
}
elseif ($PurgeData) {
    $dataSafety = Test-SafeTargetRoot -FullPath $resolvedDataDir
    if ($null -ne $dataSafety) {
        Add-Error "拒绝删除数据目录 $resolvedDataDir：$dataSafety。"
    }
    elseif ($resolvedDataDir -ieq $resolvedInstallDir) {
        Add-Error "数据目录与安装目录相同，拒绝删除：$resolvedDataDir。"
    }
    elseif (-not (Test-Path -LiteralPath $resolvedDataDir)) {
        Write-Step "设置和日志目录不存在（无需删除）：$resolvedDataDir"
    }
    elseif (-not (Test-Path -LiteralPath $resolvedDataDir -PathType Container)) {
        Add-Error "数据目录路径存在但不是文件夹，拒绝删除：$resolvedDataDir。"
    }
    elseif ($explicitDataDir -and -not (Test-AppDataDirectory -Path $resolvedDataDir)) {
        # -DataDir is a testing switch; with -PurgeData it may only remove a directory that clearly
        # looks like the app's data folder (settings.json + a log file, or a leaf named BTAudioBridge
        # with one of them), so a mistyped path cannot be deleted recursively.
        Add-Error "拒绝删除数据目录 $resolvedDataDir：-DataDir 指定的目录必须同时包含 settings.json 与 app.log（或 app.log.1），或者目录名为 BTAudioBridge 且至少包含其中一个；它看起来不是蓝牙声桥的设置与日志目录。"
    }
    else {
        try {
            Remove-Item -LiteralPath $resolvedDataDir -Recurse -Force -ErrorAction Stop
            if (Test-Path -LiteralPath $resolvedDataDir) {
                Add-Error "设置和日志目录仍存在，未能完全删除：$resolvedDataDir"
            }
            else {
                Write-Step "已删除设置和日志目录（-PurgeData）：$resolvedDataDir"
            }
        }
        catch {
            Add-Error "删除设置和日志目录失败（$resolvedDataDir）：$($_.Exception.Message)"
        }
    }
}
else {
    if (Test-Path -LiteralPath $resolvedDataDir -PathType Container) {
        Write-Step "已保留设置和日志：$resolvedDataDir（如需彻底删除，请手动删除该目录，或重新运行卸载并加 -PurgeData）"
    }
    elseif (Test-Path -LiteralPath $resolvedDataDir) {
        Write-Step "设置和日志路径存在但不是文件夹，未删除也未处理：$resolvedDataDir"
    }
    else {
        Write-Step "未发现设置和日志目录（无需保留）：$resolvedDataDir"
    }
}

# 6. Summary.
Write-Host ''
if ($script:Warnings.Count -gt 0) {
    Write-Host "[uninstall] 警告 $($script:Warnings.Count) 项："
    foreach ($warning in $script:Warnings) {
        Write-Host "  - $warning"
    }
}

if ($script:Errors.Count -gt 0) {
    [Console]::Error.WriteLine("[uninstall] 卸载未完全成功（$($script:Errors.Count) 项失败）：")
    foreach ($errorItem in $script:Errors) {
        [Console]::Error.WriteLine("  - $errorItem")
    }

    [Console]::Error.WriteLine('[uninstall] 请根据上面的错误处理后重新运行卸载。')
    Exit-Uninstall -Code 1
}

Write-Step '卸载完成。'
Exit-Uninstall -Code 0
