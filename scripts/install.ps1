[CmdletBinding()]
param(
    [string]$InstallDir,
    [switch]$NoShortcuts,
    [switch]$NoStartup,
    [switch]$NoLaunch
)

# Installs BTAudioBridge from the package root (the parent of this script's folder) into
# %LOCALAPPDATA%\Programs\BTAudioBridge, creates the Start Menu and Desktop shortcuts and starts the
# installed app detached from the installer console. Run it through Install.cmd in the extracted
# package, or directly:
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\install.ps1
#
# Behaviour:
#   * Any running BTAudioBridge instance in this session is asked to exit via `--exit` and waited for
#     (the helper's exit code is not enough: the app releases its single-instance mutex just before
#     shutting down). Copying starts only after every process is gone; no process is force-killed.
#   * Target guard: the install directory must be absent, empty, or a previous BTAudioBridge install
#     (BTAudioBridge.exe + Uninstall.cmd, and no installer files). A foreign non-empty directory, a
#     file, a source checkout, a package folder, or the package root itself is rejected before any
#     change: uninstall.ps1 removes the install directory recursively, so the installer must never
#     adopt an unrelated directory that a later uninstall would delete.
#   * The package payload is copied into the install directory except the installer-only files
#     Install.cmd and scripts\install.ps1. Uninstall.cmd/scripts\uninstall.ps1 (self-uninstall) and
#     LICENSE/THIRD_PARTY_NOTICES.md/README.md (notices/documentation) are copied too. User
#     settings/logs in %APPDATA%\BTAudioBridge are never touched here.
#   * The app owns startup registration and reconciles HKCU\...\Run\BTAudioBridge on every launch. The
#     installer pre-writes `"<install exe>" --minimized` only when the saved settings ask for startup
#     (or no settings exist yet) and Startup Apps has not disabled the entry; it never overrides an
#     explicit "off" or a system disable. The app then agrees with that state on first launch.
#   * The installed app is started without --minimized so the settings window opens once; later
#     logons use --minimized via the Run entry. It is launched through the Windows shell
#     (Start-Process / ShellExecute), NOT as a plain child process. A CreateProcess child may inherit
#     the installer's handles/console/job-object context and be affected when that console/window
#     closes; the first normal-integrity run could not prove whether that happened (the low-integrity
#     verification shell could not see the normal-integrity process, and app.log kept receiving
#     connect/volume lines after the installer window closed). ShellExecute launches through the shell
#     without that inherited context, so the tray app should keep running after Install.cmd's window
#     closes. Start-Process -PassThru still gives a PID for the immediate-exit check; a failed
#     copy/shortcut/launch is reported clearly and exits non-zero. Normal-integrity launch/console-close
#     persistence was confirmed by the user after reinstall (low-integrity sandboxes cannot run
#     ShellExecute; see -NoLaunch below).
#
# Testing switches (not needed for normal use; see README "脚本测试开关"):
#   -InstallDir <path>  install to another directory instead of %LOCALAPPDATA%\Programs\BTAudioBridge
#                       (must be absent, empty, or a previous BTAudioBridge install; never the
#                       package root itself or a foreign non-empty directory)
#   -NoShortcuts        do not create the Start Menu / Desktop shortcuts
#   -NoStartup          do not pre-write HKCU Run (the launched app still reconciles startup itself)
#   -NoLaunch           do not start the installed app (copy/shortcuts/startup entry only); use this in
#                       low-integrity/automation runs where ShellExecute may hang
#
# Note for automation: with the shell launch the tray app no longer inherits the installer's handles, so
# capturing the installer's output (pipeline, CI log, redirect) is not held open by the app. In
# low-integrity/restricted environments ShellExecute itself can hang, so sandbox/automation installs
# should pass -NoLaunch and start the app separately (or use the installed shortcuts); -NoLaunch only
# skips the launch and keeps copying, shortcuts and the startup entry unchanged.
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
    Write-Host "[install] $Message"
}

function Add-Warning {
    param([string]$Message)
    $script:Warnings.Add($Message)
    Write-Host "[install] WARNING: $Message"
}

function Add-Error {
    param([string]$Message)
    $script:Errors.Add($Message)
    [Console]::Error.WriteLine("[install] ERROR: $Message")
}

function Fail {
    param([string]$Message)
    [Console]::Error.WriteLine("[install] ERROR: $Message")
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

# Refuses targets that must never be used as an install root (drive roots, Windows/user profile
# folders, Program Files, AppData roots). Returns $null when the path is acceptable, otherwise a
# short Chinese reason.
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

# ---------------------------------------------------------------------
# Process handling (shared contract with uninstall.ps1: wait for the app process to disappear,
# never force-kill it; a timeout is a clear failure)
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

# Stops every BTAudioBridge process in this session: sends --exit with a helper executable, waits for
# the helper, then polls until no BTAudioBridge process remains. Returns $true when the app is gone
# (or was not running). On timeout it reports the remaining PIDs, does not kill anything and returns
# $false.
function Stop-RunningApp {
    param(
        [string]$InstalledExe,
        [string]$FallbackExe,
        [string]$ActionLabel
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
    Write-Step "发送 --exit 并等待进程退出（$ActionLabel）..."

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
        Add-Error "无法停止正在运行的 BTAudioBridge（PID $ids）：找不到可用于发送 --exit 的可执行文件。请先从托盘菜单退出，然后重试。"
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
        Add-Error "等待 BTAudioBridge 退出超时：进程仍在运行（PID $remainingIds）。没有强制结束进程；请从托盘菜单退出后重试。"
        return $false
    }

    Write-Step 'BTAudioBridge 已退出，进程已全部消失。'
    return $true
}

# ---------------------------------------------------------------------
# Registry helpers (run key / StartupApproved) and saved-settings read
# ---------------------------------------------------------------------

function Get-RegistryValueInfo {
    param([string]$SubKey, [string]$Name)

    try {
        $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($SubKey, $false)
        if ($null -eq $key) {
            return [pscustomobject]@{ Exists = $false; Value = $null; Error = $null }
        }

        try {
            $value = $key.GetValue($Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            if ($null -eq $value) {
                return [pscustomobject]@{ Exists = $false; Value = $null; Error = $null }
            }

            return [pscustomobject]@{ Exists = $true; Value = $value; Error = $null }
        }
        finally {
            $key.Dispose()
        }
    }
    catch {
        return [pscustomobject]@{ Exists = $false; Value = $null; Error = $_.Exception.Message }
    }
}

function Set-StartupRunValue {
    param([string]$Command)

    $key = $null
    try {
        $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($RunKeyPath, $true)
        if ($null -eq $key) {
            $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($RunKeyPath)
        }

        if ($null -eq $key) {
            return '无法打开 HKCU Run 键（可能被策略或权限限制）'
        }

        $key.SetValue($RunValueName, $Command, [Microsoft.Win32.RegistryValueKind]::String)
        return $null
    }
    catch {
        return $_.Exception.Message
    }
    finally {
        if ($null -ne $key) {
            try {
                $key.Dispose()
            }
            catch {
                # Best-effort.
            }
        }
    }
}

# Returns 'On', 'Off' or 'Unknown' (defer to the app). Mirrors the app's default: missing settings
# mean startup on. When the file exists but cannot be parsed, the app may still parse it (it allows
# comments/trailing commas) and may have startup off, so the installer does not guess - the app
# reconciles Run itself on launch.
function Get-StartupDesire {
    $appData = [Environment]::GetFolderPath('ApplicationData')
    if ([string]::IsNullOrWhiteSpace($appData)) {
        return 'Unknown'
    }

    $settingsPath = Join-Path (Join-Path $appData 'BTAudioBridge') 'settings.json'
    if (-not (Test-Path -LiteralPath $settingsPath -PathType Leaf)) {
        return 'On'
    }

    try {
        $raw = Get-Content -LiteralPath $settingsPath -Raw -Encoding UTF8
        $parsed = $raw | ConvertFrom-Json
        if ($null -eq $parsed) {
            return 'Unknown'
        }

        $startupProperty = $null
        foreach ($property in @($parsed.PSObject.Properties)) {
            if ($property.Name -ieq 'startWithWindows') {
                $startupProperty = $property
                break
            }
        }

        if ($null -eq $startupProperty) {
            return 'On'
        }

        if ($startupProperty.Value -is [bool]) {
            if ($startupProperty.Value) {
                return 'On'
            }

            return 'Off'
        }

        return 'Unknown'
    }
    catch {
        return 'Unknown'
    }
}

# 'Disabled' when Startup Apps has the entry disabled (StartupApproved first byte 0x03), 'Enabled'
# otherwise, 'Unknown' when the registry cannot be read (defer to the app).
function Get-StartupApprovedState {
    $info = Get-RegistryValueInfo -SubKey $ApprovedKeyPath -Name $RunValueName
    if ($null -ne $info.Error) {
        return 'Unknown'
    }

    if (-not $info.Exists) {
        return 'Enabled'
    }

    $value = $info.Value
    if ($value -is [byte[]] -and $value.Length -gt 0 -and $value[0] -eq 0x03) {
        return 'Disabled'
    }

    return 'Enabled'
}

# ---------------------------------------------------------------------
# Shortcuts and launch
# ---------------------------------------------------------------------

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

function New-AppShortcut {
    param(
        [string]$ShortcutPath,
        [string]$TargetExe,
        [string]$WorkingDirectory
    )

    $parent = Split-Path -Parent $ShortcutPath
    if (-not (Test-Path -LiteralPath $parent -PathType Container)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }

    $shell = $null
    $shortcut = $null
    try {
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($ShortcutPath)
        $shortcut.TargetPath = $TargetExe
        $shortcut.WorkingDirectory = $WorkingDirectory
        $shortcut.IconLocation = "$TargetExe,0"
        $shortcut.Description = '蓝牙声桥 - 把电脑变成蓝牙音频接收端'
        $shortcut.Save()
    }
    finally {
        if ($null -ne $shortcut) {
            try { [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shortcut) } catch { }
        }

        if ($null -ne $shell) {
            try { [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) } catch { }
        }
    }
}

function Start-InstalledApp {
    param([string]$ExePath, [string]$WorkingDirectory, [int]$VerifyMs = 2500)

    $process = $null
    try {
        # Launch through the Windows shell (Start-Process = ShellExecute; no redirected handles and no
        # UseShellExecute=false). A CreateProcess child may inherit the installer's handles/console/
        # job-object context and be affected when that console/window closes; the first normal-integrity
        # run could not prove whether that happened (low-integrity process visibility was limited;
        # app.log kept receiving connect/volume lines after the installer window closed). ShellExecute
        # launches through the shell without that inherited context, so closing Install.cmd's window
        # should leave the tray app running. -PassThru still returns a process object for the PID and
        # the immediate-exit check.
        $process = Start-Process -FilePath $ExePath -WorkingDirectory $WorkingDirectory -PassThru -ErrorAction Stop
        if ($null -eq $process) {
            return [pscustomobject]@{ Ok = $false; Pid = $null; Error = 'Start-Process 未返回进程对象，无法确认应用已启动' }
        }

        $exited = $process.WaitForExit($VerifyMs)
        if ($exited) {
            return [pscustomobject]@{ Ok = $false; Pid = $process.Id; Error = "应用启动后立即退出（退出码 $($process.ExitCode)）" }
        }

        return [pscustomobject]@{ Ok = $true; Pid = $process.Id; Error = $null }
    }
    catch {
        return [pscustomobject]@{ Ok = $false; Pid = $null; Error = $_.Exception.Message }
    }
    finally {
        if ($null -ne $process) {
            try {
                $process.Dispose()
            }
            catch {
                # Best-effort; the shell-launched app keeps running independently of this process.
            }
        }
    }
}

# ---------------------------------------------------------------------
# Package copy
# ---------------------------------------------------------------------

function Copy-PackageTree {
    param(
        [string]$SourceDir,
        [string]$DestinationDir,
        [string]$SourceRoot,
        [string[]]$Excluded
    )

    if ([string]::IsNullOrEmpty($SourceRoot)) {
        $SourceRoot = (Get-Item -LiteralPath $SourceDir).FullName.TrimEnd([char]'\')
    }

    foreach ($item in @(Get-ChildItem -LiteralPath $SourceDir -Force)) {
        $relative = $item.FullName.Substring($SourceRoot.Length).TrimStart([char]'\')
        if ($Excluded -contains $relative) {
            continue
        }

        $destination = Join-Path $DestinationDir $item.Name
        if ($item.PSIsContainer) {
            if (-not (Test-Path -LiteralPath $destination -PathType Container)) {
                New-Item -ItemType Directory -Path $destination -Force | Out-Null
            }

            Copy-PackageTree -SourceDir $item.FullName -DestinationDir $destination -SourceRoot $SourceRoot -Excluded $Excluded
        }
        else {
            Copy-Item -LiteralPath $item.FullName -Destination $destination -Force -ErrorAction Stop
        }
    }
}

# ---------------------------------------------------------------------
# Main
# ---------------------------------------------------------------------

$packageRoot = Split-Path -Parent $PSScriptRoot
$sourceExe = Join-Path $packageRoot 'BTAudioBridge.exe'

$requiredPackageFiles = @(
    'BTAudioBridge.exe',
    'BTAudioBridge.dll',
    'BTAudioBridge.runtimeconfig.json',
    'Assets\app.ico',
    'NAudio.Wasapi.dll',
    'Uninstall.cmd',
    'scripts\uninstall.ps1',
    'LICENSE',
    'THIRD_PARTY_NOTICES.md',
    'README.md'
)
foreach ($requiredFile in $requiredPackageFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $packageRoot $requiredFile) -PathType Leaf)) {
        Fail "安装脚本必须从完整的发布包运行：未找到 '$requiredFile'（包根目录：$packageRoot）。请先运行 scripts\publish.ps1 生成 dist 发布包，或解压 BTAudioBridge-1.0.0-win-x64.zip 后运行其中的 Install.cmd。"
    }
}

$sourceRoot = (Get-Item -LiteralPath $packageRoot).FullName.TrimEnd([char]'\')

$defaultInstallDir = Get-DefaultInstallDir
$usingDefaultDir = $false
if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    if ([string]::IsNullOrWhiteSpace($defaultInstallDir)) {
        Fail '无法确定默认安装目录（LOCALAPPDATA 为空）。请使用 -InstallDir 指定安装目录。'
    }

    $targetDir = Get-FullPath $defaultInstallDir
    $usingDefaultDir = $true
}
else {
    $targetDir = Get-FullPath $InstallDir
}

if ([string]::IsNullOrWhiteSpace($targetDir)) {
    Fail '安装目录为空。请检查 -InstallDir，或确认 LOCALAPPDATA 已设置。'
}

$safety = Test-SafeTargetRoot -FullPath $targetDir
if ($null -ne $safety) {
    Fail "拒绝安装到 $targetDir：$safety。"
}

$sameDirectory = ($targetDir -ieq $sourceRoot)
if ($sameDirectory) {
    Fail "安装源与安装目录相同：$targetDir。请先把发布包移动到安装目录之外，再运行 Install.cmd / scripts\install.ps1；安装脚本不会把发布包自身当作安装目录（否则后续卸载会删除发布包）。"
}

if ($targetDir.StartsWith($sourceRoot + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
    Fail "安装目录不能位于发布包内部：$targetDir（发布包根目录：$sourceRoot）。"
}

if ($sourceRoot.StartsWith($targetDir + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
    Fail "安装目录不能是发布包的上级目录：$targetDir（发布包根目录：$sourceRoot）。"
}

$hasPackageMarkers = (Test-Path -LiteralPath (Join-Path $targetDir 'Install.cmd') -PathType Leaf) -or
    (Test-Path -LiteralPath (Join-Path $targetDir 'scripts\install.ps1') -PathType Leaf)
if ($hasPackageMarkers) {
    Fail "目标目录看起来是发布包（含 Install.cmd 或 scripts\install.ps1），不是安装目录：$targetDir。请把发布包移动到安装目录之外再运行 Install.cmd，或换一个空目录。"
}

if (Test-Path -LiteralPath (Join-Path $targetDir 'BTAudioBridge.slnx') -PathType Leaf) {
    Fail "目标目录看起来是源码仓库，不是安装目录：$targetDir。请换一个目录（默认：$defaultInstallDir）。"
}

if ((Test-Path -LiteralPath $targetDir) -and -not (Test-Path -LiteralPath $targetDir -PathType Container)) {
    Fail "安装目录路径已存在但不是文件夹：$targetDir。拒绝覆盖；请换一个不存在的目录或空目录。"
}

if (Test-Path -LiteralPath $targetDir -PathType Container) {
    # An existing directory is acceptable only when it is empty or a previous install
    # (BTAudioBridge.exe + Uninstall.cmd). Anything else is a foreign directory: adopting it would make
    # a later uninstall delete unrelated files.
    $hasInstallMarkers = $true
    foreach ($marker in @('BTAudioBridge.exe', 'Uninstall.cmd')) {
        if (-not (Test-Path -LiteralPath (Join-Path $targetDir $marker) -PathType Leaf)) {
            $hasInstallMarkers = $false
            break
        }
    }

    if (-not $hasInstallMarkers) {
        $existingItems = @(Get-ChildItem -LiteralPath $targetDir -Force)
        if ($existingItems.Count -gt 0) {
            Fail "目标目录已存在且非空，但不是已有的 BTAudioBridge 安装目录：$targetDir。为避免以后卸载时误删无关文件，安装脚本只接受不存在、空目录，或同时含 BTAudioBridge.exe 与 Uninstall.cmd 的旧安装目录；请换一个空目录，或手动清理该目录后重试。"
        }
    }
}

Write-Host ''
Write-Step '=== 蓝牙声桥（BTAudioBridge）安装 ==='
Write-Step "安装源：$sourceRoot"
Write-Step "安装目录：$targetDir"
if ($usingDefaultDir) {
    Write-Step '（默认安装目录：%LOCALAPPDATA%\Programs\BTAudioBridge）'
}

# 1. Stop a running instance first (old install, or any BTAudioBridge in this session) so the exe and
#    DLLs are not locked while copying and so the launch below starts the new version. Never force-kill.
if (-not (Stop-RunningApp -InstalledExe (Join-Path $targetDir 'BTAudioBridge.exe') -FallbackExe $sourceExe -ActionLabel '安装前停止旧实例')) {
    exit 1
}

# 2. Copy the package over the install directory. Installer-only files are excluded so the installed
#    folder is recognisable as an install (it has Uninstall.cmd + scripts\uninstall.ps1, not
#    Install.cmd / scripts\install.ps1), which uninstall.ps1 also uses to infer its target. The
#    notices/docs (LICENSE, THIRD_PARTY_NOTICES.md, README.md) are copied as part of the payload.
Write-Step "正在复制文件到 $targetDir ..."
try {
    if (-not (Test-Path -LiteralPath $targetDir -PathType Container)) {
        New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
    }

    Copy-PackageTree -SourceDir $sourceRoot -DestinationDir $targetDir -SourceRoot $sourceRoot -Excluded @('Install.cmd', 'scripts\install.ps1')
}
catch {
    Fail "复制文件失败：$($_.Exception.Message)。请确认当前用户可以写入 $targetDir（低完整性/受控环境可能拒绝写入 %LOCALAPPDATA%），且没有其他程序占用其中的文件，然后重新运行安装。"
}

Write-Step '文件复制完成。'

$targetExe = Join-Path $targetDir 'BTAudioBridge.exe'
foreach ($installedFile in @('BTAudioBridge.exe', 'BTAudioBridge.dll', 'Assets\app.ico', 'NAudio.Wasapi.dll', 'Uninstall.cmd', 'scripts\uninstall.ps1', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'README.md')) {
    if (-not (Test-Path -LiteralPath (Join-Path $targetDir $installedFile) -PathType Leaf)) {
        Fail "安装后缺少文件 '$installedFile'（安装目录：$targetDir）。安装未完成，请重新运行安装。"
    }
}

# 3. Startup entry. The app reconciles HKCU Run against settings and StartupApproved on every launch;
#    the installer only pre-writes the entry when the saved settings ask for startup (or are absent)
#    and the entry is not disabled in Startup Apps, so a fresh install is registered even if the app's
#    first launch is delayed, and a user's explicit "off"/system disable is never overridden.
$startupSummary = ''
if ($NoStartup) {
    Write-Step '跳过开机自启项写入（-NoStartup）；应用启动后仍会按自身设置与系统实际状态同步。'
    $startupSummary = '安装脚本未写（-NoStartup）；由应用启动后同步'
}
else {
    $desire = Get-StartupDesire
    $approved = Get-StartupApprovedState
    if ($desire -eq 'Off') {
        Write-Step '已保存的设置关闭了开机自启，安装脚本不写 HKCU Run；应用启动后会按系统实际状态同步。'
        $startupSummary = '按已有设置保持关闭（未写 Run）'
    }
    elseif ($desire -eq 'Unknown') {
        Write-Step '无法确定已保存的开机自启设置，跳过脚本写入，由应用启动时同步 HKCU Run。'
        $startupSummary = '交由应用同步（设置不可读）'
    }
    elseif ($approved -eq 'Disabled') {
        Write-Step '系统的“启动应用”已禁用 BTAudioBridge，安装脚本不覆盖该设置；应用启动后会同步为关闭。'
        $startupSummary = '系统已禁用，未覆盖'
    }
    elseif ($approved -eq 'Unknown') {
        Write-Step '无法读取 StartupApproved 状态，跳过脚本写入，由应用启动时同步 HKCU Run。'
        $startupSummary = '交由应用同步（StartupApproved 不可读）'
    }
    else {
        $startupCommand = '"' + $targetExe + '" --minimized'
        $startupError = Set-StartupRunValue -Command $startupCommand
        if ($null -eq $startupError) {
            Write-Step "已写入开机自启项：HKCU\Software\Microsoft\Windows\CurrentVersion\Run\BTAudioBridge = $startupCommand"
            $startupSummary = '已写入 HKCU Run（指向安装目录，--minimized）'
        }
        else {
            Add-Warning "无法写入开机自启项（$startupError）。应用启动后会按系统实际状态显示；安装继续。"
            $startupSummary = '写入失败（已交由应用同步）'
        }
    }
}

# 4. Shortcuts. Start Menu is required; the Desktop shortcut is optional (a failure there is a warning).
$createdShortcuts = New-Object System.Collections.Generic.List[string]
if ($NoShortcuts) {
    Write-Step '跳过快捷方式创建（-NoShortcuts）。'
}
else {
    $shortcutPaths = Get-ShortcutPaths

    if ($null -eq $shortcutPaths.StartMenu) {
        Add-Error '无法确定开始菜单目录，未创建开始菜单快捷方式。'
    }
    else {
        try {
            New-AppShortcut -ShortcutPath $shortcutPaths.StartMenu -TargetExe $targetExe -WorkingDirectory $targetDir
            if (-not (Test-Path -LiteralPath $shortcutPaths.StartMenu -PathType Leaf)) {
                throw "快捷方式文件未生成：$($shortcutPaths.StartMenu)"
            }

            Write-Step "已创建开始菜单快捷方式：$($shortcutPaths.StartMenu)"
            $createdShortcuts.Add($shortcutPaths.StartMenu)
        }
        catch {
            Add-Error "创建开始菜单快捷方式失败（$($shortcutPaths.StartMenu)）：$($_.Exception.Message)"
        }
    }

    if ($null -eq $shortcutPaths.Desktop) {
        Add-Warning '无法确定桌面目录，未创建桌面快捷方式。'
    }
    else {
        try {
            New-AppShortcut -ShortcutPath $shortcutPaths.Desktop -TargetExe $targetExe -WorkingDirectory $targetDir
            if (-not (Test-Path -LiteralPath $shortcutPaths.Desktop -PathType Leaf)) {
                throw "快捷方式文件未生成：$($shortcutPaths.Desktop)"
            }

            Write-Step "已创建桌面快捷方式：$($shortcutPaths.Desktop)"
            $createdShortcuts.Add($shortcutPaths.Desktop)
        }
        catch {
            Add-Warning "创建桌面快捷方式失败（$($shortcutPaths.Desktop)）：$($_.Exception.Message)（桌面快捷方式为可选项，安装继续）"
        }
    }
}

# 5. Launch the installed app without --minimized so the settings window opens once. Start-Process
#    (ShellExecute) starts it detached from this installer console, so it survives Install.cmd's
#    window closing; -NoLaunch skips only this step (shell/automation runs where ShellExecute may hang).
$launchSummary = ''
if ($NoLaunch) {
    Write-Step '跳过启动应用（-NoLaunch）。'
    $launchSummary = '未启动（-NoLaunch）'
}
else {
    Write-Step "正在启动：$targetExe"
    $launch = Start-InstalledApp -ExePath $targetExe -WorkingDirectory $targetDir -VerifyMs 2500
    if (-not $launch.Ok) {
        Add-Error "启动安装后的应用失败：$($launch.Error)。请手动运行 $targetExe（或开始菜单/桌面快捷方式），并检查 %APPDATA%\BTAudioBridge\app.log。"
        $launchSummary = '启动失败'
    }
    else {
        Write-Step "应用已启动（PID $($launch.Pid)，已与安装器控制台分离）。"
        $launchSummary = "已启动（PID $($launch.Pid)，独立于安装器控制台）"
    }
}

# 6. Summary. Settings/logs are untouched; a non-zero exit means at least one step failed.
Write-Host ''
Write-Step "安装目录：$targetDir"
Write-Step "开机自启：$startupSummary"
Write-Step "应用：$launchSummary"
if ($NoShortcuts) {
    Write-Step '快捷方式：已跳过（-NoShortcuts）'
}
elseif ($createdShortcuts.Count -gt 0) {
    Write-Step "快捷方式：$($createdShortcuts -join '; ')"
}
else {
    Write-Step '快捷方式：未创建'
}

if ($script:Warnings.Count -gt 0) {
    Write-Host "[install] 警告 $($script:Warnings.Count) 项："
    foreach ($warning in $script:Warnings) {
        Write-Host "  - $warning"
    }
}

if ($script:Errors.Count -gt 0) {
    [Console]::Error.WriteLine("[install] 安装未完全成功（$($script:Errors.Count) 项失败）：")
    foreach ($errorItem in $script:Errors) {
        [Console]::Error.WriteLine("  - $errorItem")
    }

    [Console]::Error.WriteLine('[install] 请根据上面的错误处理后重新运行安装。已启动的应用可在托盘退出后重试。')
    exit 1
}

Write-Step '安装成功。'
Write-Step '设置与日志位于 %APPDATA%\BTAudioBridge，不会随安装/卸载删除。'
if ($NoLaunch) {
    Write-Step "提示：已按 -NoLaunch 跳过启动；请手动运行 $targetExe（或开始菜单/桌面快捷方式）启动。"
}
else {
    Write-Step '提示：现在可以关闭安装器窗口；应用已与安装器控制台分离，会继续在托盘运行。关闭设置窗口也只隐藏到托盘，从托盘菜单“退出”才会真正退出。'
}
exit 0
