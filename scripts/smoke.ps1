[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [switch]$SkipBuild,
    [switch]$SkipExitTimeout,
    [string]$ScreenshotDir
)

# Lifecycle smoke test for the BTAudioBridge tray app (Task 9):
#   --minimized start (no window) -> second --minimized (silent exit) -> second normal launch
#   (shows the hidden window) -> close window hides to tray -> second normal launch re-opens it
#   -> --exit (exit 0, process gone) -> normal primary launch shows the window -> --exit
#   -> --exit timeout when the mutex is held (exit 2).
# It also verifies the app.log / settings.json files and the HKCU Run entry when this session is
# allowed to write them; in a low-integrity sandbox those checks are reported as SKIP (the app still
# starts and follows the actual, read-only state) instead of producing a false failure.
#
# Process.Start (UseShellExecute=false) is used instead of Start-Process on purpose: it gives exact
# exit codes, avoids ShellExecute quirks with paths under sandboxed workspaces, and does not let the
# long-lived app inherit this script's console handles.
#
# When HKCU Run is writable, the normal app startup reconciles the Run value to this worktree's exe
# (expected during development; install/uninstall scripts in Task 11/12 will install/repair it).
# The file must stay UTF-8 with BOM: Windows PowerShell 5.1 reads BOM-less scripts as ANSI and would
# mis-decode the Chinese literals used for log/window assertions.

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$repoRoot = Split-Path -Parent $PSScriptRoot
$buildScript = Join-Path $PSScriptRoot 'build.ps1'
$exePath = Join-Path $repoRoot "src\BTAudioBridge\bin\$Configuration\net10.0-windows10.0.19041.0\BTAudioBridge.exe"
$appDataDir = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'BTAudioBridge'
$logPath = Join-Path $appDataDir 'app.log'
$settingsPath = Join-Path $appDataDir 'settings.json'
$runKeyPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$approvedKeyPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
$runValueName = 'BTAudioBridge'
$mutexName = 'Local\BTAudioBridge.SingleInstance'
$windowTitle = '蓝牙声桥'

$script:PassCount = 0
$script:Failures = New-Object System.Collections.Generic.List[string]
$script:Skips = New-Object System.Collections.Generic.List[string]

$primary = $null
$heldMutex = $null
$smokeStart = Get-Date

function Write-Step {
    param([string]$Message)
    Write-Host "[smoke] $Message"
}

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if ($Condition) {
        Write-Host "[smoke] PASS  $Message"
        $script:PassCount++
    }
    else {
        [Console]::Error.WriteLine("[smoke] FAIL  $Message")
        $script:Failures.Add($Message)
        throw "smoke check failed: $Message"
    }
}

function Skip-Check {
    param([string]$Message)
    Write-Host "[smoke] SKIP  $Message"
    $script:Skips.Add($Message)
}

function Get-AppProcesses {
    return @(Get-Process -Name 'BTAudioBridge' -ErrorAction SilentlyContinue)
}

function New-AppStartInfo {
    param([string]$Arguments)
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exePath
    $psi.Arguments = $Arguments
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = $true
    $psi.WorkingDirectory = Split-Path -Parent $exePath
    return $psi
}

function Start-AppProcess {
    param([string]$Arguments)
    return [System.Diagnostics.Process]::Start((New-AppStartInfo -Arguments $Arguments))
}

function Invoke-ChildApp {
    param([string]$Arguments = '', [int]$TimeoutMs = 10000)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $proc = Start-AppProcess -Arguments $Arguments
    $exited = $proc.WaitForExit($TimeoutMs)
    $sw.Stop()
    $code = $null
    if ($exited) {
        $code = $proc.ExitCode
    }

    return [pscustomobject]@{
        Process = $proc
        Exited = $exited
        ExitCode = $code
        ElapsedMs = $sw.ElapsedMilliseconds
    }
}

function Invoke-ExitHelper {
    param([int]$TimeoutMs = 15000)
    return Invoke-ChildApp -Arguments '--exit' -TimeoutMs $TimeoutMs
}

function Wait-PrimaryWindow {
    param([System.Diagnostics.Process]$Process, [int]$TimeoutMs = 8000)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        if ($Process.HasExited) {
            return $false
        }

        $Process.Refresh()
        if ($Process.MainWindowHandle -ne [IntPtr]::Zero -and $Process.MainWindowTitle -eq $windowTitle) {
            return $true
        }

        Start-Sleep -Milliseconds 100
    }

    $Process.Refresh()
    return ($Process.MainWindowHandle -ne [IntPtr]::Zero -and $Process.MainWindowTitle -eq $windowTitle)
}

function Wait-PrimaryWindowHidden {
    param([System.Diagnostics.Process]$Process, [int]$TimeoutMs = 5000)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        if ($Process.HasExited) {
            return $false
        }

        $Process.Refresh()
        if ($Process.MainWindowHandle -eq [IntPtr]::Zero) {
            return $true
        }

        Start-Sleep -Milliseconds 100
    }

    $Process.Refresh()
    return ($Process.MainWindowHandle -eq [IntPtr]::Zero)
}

function Test-AppDataWritable {
    try {
        if (-not (Test-Path -LiteralPath $appDataDir -PathType Container)) {
            New-Item -ItemType Directory -Path $appDataDir -Force | Out-Null
        }

        $probe = Join-Path $appDataDir ("smoke-probe-{0}.tmp" -f $PID)
        Set-Content -LiteralPath $probe -Value 'probe' -Encoding ASCII
        Remove-Item -LiteralPath $probe -Force -ErrorAction SilentlyContinue
        return $true
    }
    catch {
        return $false
    }
}

function Test-RunKeyWritable {
    $probeName = 'BTAudioBridgeSmokeProbe'
    try {
        New-ItemProperty -Path $runKeyPath -Name $probeName -Value 'probe' -PropertyType String -Force -ErrorAction Stop | Out-Null
        Remove-ItemProperty -Path $runKeyPath -Name $probeName -ErrorAction Stop
        return $true
    }
    catch {
        try {
            Remove-ItemProperty -Path $runKeyPath -Name $probeName -ErrorAction SilentlyContinue
        }
        catch {
            # Best-effort cleanup of the probe value.
        }

        return $false
    }
}

function Get-RunValue {
    try {
        $value = (Get-ItemProperty -Path $runKeyPath -Name $runValueName -ErrorAction Stop).$runValueName
        if ($null -eq $value) {
            return $null
        }

        return [string]$value
    }
    catch {
        return $null
    }
}

function Test-StartupApprovedDisabled {
    try {
        $value = (Get-ItemProperty -Path $approvedKeyPath -Name $runValueName -ErrorAction Stop).$runValueName
        return (($value -is [byte[]]) -and ($value.Length -gt 0) -and ($value[0] -eq 0x03))
    }
    catch {
        return $false
    }
}

function Save-Screenshot {
    param([string]$Path)
    try {
        Add-Type -AssemblyName System.Windows.Forms
        Add-Type -AssemblyName System.Drawing
        $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
        $bitmap = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
        }
        finally {
            $graphics.Dispose()
        }

        $directory = Split-Path -Parent $Path
        if ($directory -and -not (Test-Path -LiteralPath $directory -PathType Container)) {
            New-Item -ItemType Directory -Path $directory -Force | Out-Null
        }

        $bitmap.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
        $bitmap.Dispose()
        Write-Host "[smoke] screenshot saved: $Path"
    }
    catch {
        Write-Warning "[smoke] screenshot failed: $($_.Exception.Message)"
    }
}

$exitCode = 0
try {
    if (-not $SkipBuild) {
        if (-not (Test-Path -LiteralPath $buildScript -PathType Leaf)) {
            throw "Build script not found: $buildScript"
        }

        Write-Step "building ($Configuration) ..."
        & $buildScript -Configuration $Configuration
        if ($LASTEXITCODE -ne 0) {
            throw "Build failed with exit code $LASTEXITCODE; smoke checks were not run."
        }
    }

    if (-not (Test-Path -LiteralPath $exePath -PathType Leaf)) {
        throw "App executable not found: $exePath. Run scripts/build.ps1 first (or omit -SkipBuild)."
    }

    Write-Step "exe: $exePath"
    Write-Step "app data: $appDataDir"

    # Probe whether this session can write the real user-data folder and HKCU Run key once. In a
    # low-integrity sandbox both are read-only; the app is expected to keep running using the actual
    # (read-only) startup state, so the file/Run assertions become SKIP instead of flaky failures.
    $canWriteAppData = Test-AppDataWritable
    $canWriteRunKey = Test-RunKeyWritable
    $approvedDisabled = Test-StartupApprovedDisabled
    $previousRunValue = Get-RunValue
    Write-Step "writable: AppData=$canWriteAppData, HKCU Run=$canWriteRunKey, StartupApproved disabled=$approvedDisabled"
    if ($null -ne $previousRunValue) {
        Write-Step "previous HKCU Run value: $previousRunValue"
    }

    # A stale instance would make every single-instance check meaningless. Ask it to exit via --exit
    # first; never force-kill it.
    $existing = @(Get-AppProcesses)
    if ($existing.Count -gt 0) {
        $existingIds = ($existing | ForEach-Object { $_.Id }) -join ', '
        Write-Step "found $($existing.Count) running BTAudioBridge process(es) (pids: $existingIds); sending --exit"
        $pre = Invoke-ExitHelper -TimeoutMs 15000
        $remaining = @(Get-AppProcesses)
        if ($remaining.Count -gt 0) {
            $remainingIds = ($remaining | ForEach-Object { $_.Id }) -join ', '
            throw "BTAudioBridge is already running and did not exit via --exit (pids: $remainingIds). Close it and rerun the smoke test."
        }

        if (-not $pre.Exited -or $pre.ExitCode -ne 0) {
            Write-Step "warning: pre-run --exit returned exit=$($pre.ExitCode), exited=$($pre.Exited)"
        }
    }

    # 1. --exit with no instance: idempotent no-op, exit code 0.
    $idle = Invoke-ExitHelper -TimeoutMs 15000
    Assert-True ($idle.Exited -and $idle.ExitCode -eq 0) "--exit with no running instance exits 0 (exit=$($idle.ExitCode), $($idle.ElapsedMs) ms)"

    $smokeStart = Get-Date

    # 2. Primary instance: --minimized stays running, shows no window and only creates the tray.
    $primary = Start-AppProcess -Arguments '--minimized'
    Start-Sleep -Milliseconds 2500
    $primary.Refresh()
    Assert-True (-not $primary.HasExited) "--minimized primary instance is running after 2.5 s (pid $($primary.Id))"
    Assert-True ($primary.MainWindowHandle -eq [IntPtr]::Zero -and [string]::IsNullOrEmpty($primary.MainWindowTitle)) "--minimized start shows no window (handle=$($primary.MainWindowHandle), title=[$($primary.MainWindowTitle)])"

    # 3. Startup registration is reconciled to the running exe when HKCU Run is writable.
    $expectedRun = '"' + $exePath + '" --minimized'
    $runValue = Get-RunValue
    if ($canWriteRunKey) {
        if ($approvedDisabled) {
            Skip-Check "HKCU Run entry check skipped: BTAudioBridge is disabled in Startup Apps (StartupApproved first byte 0x03); the app leaves Run untouched and syncs the setting to off."
        }
        else {
            for ($i = 0; $i -lt 30 -and ($null -eq $runValue -or $runValue -ine $expectedRun); $i++) {
                Start-Sleep -Milliseconds 100
                $runValue = Get-RunValue
            }

            Assert-True ($null -ne $runValue -and $runValue -ieq $expectedRun) "HKCU Run value BTAudioBridge points at the worktree exe with --minimized (observed: [$runValue])"
        }
    }
    else {
        Skip-Check "HKCU Run entry check skipped: this session cannot write $runKeyPath (low-integrity sandbox); the app reconciles to the actual read-only state (off) without crashing."
    }

    # 4. Second --minimized instance: silent, fast, exit 0, no window, only one process remains.
    $secondMin = Invoke-ChildApp -Arguments '--minimized' -TimeoutMs 10000
    Assert-True ($secondMin.Exited -and $secondMin.ExitCode -eq 0) "second --minimized instance exits with code 0 (exit=$($secondMin.ExitCode), $($secondMin.ElapsedMs) ms)"
    Assert-True ($secondMin.ElapsedMs -lt 5000) "second --minimized instance exits quickly ($($secondMin.ElapsedMs) ms < 5000 ms)"
    $afterSecond = @(Get-AppProcesses)
    Assert-True ($afterSecond.Count -eq 1 -and $afterSecond[0].Id -eq $primary.Id) "only the primary instance remains after the second --minimized instance (count=$($afterSecond.Count))"
    $primary.Refresh()
    Assert-True ($primary.MainWindowHandle -eq [IntPtr]::Zero -and [string]::IsNullOrEmpty($primary.MainWindowTitle)) "second --minimized instance does not show the primary window"

    # 5. Second normal launch: signals ShowWindow, exits 0, and the primary window appears.
    $secondShow = Invoke-ChildApp -Arguments '' -TimeoutMs 10000
    Assert-True ($secondShow.Exited -and $secondShow.ExitCode -eq 0) "second normal instance signals the running instance and exits with code 0 (exit=$($secondShow.ExitCode), $($secondShow.ElapsedMs) ms)"
    $shown = Wait-PrimaryWindow -Process $primary -TimeoutMs 8000
    Assert-True $shown "second normal instance makes the primary show its settings window (title=[$($primary.MainWindowTitle)], handle=$($primary.MainWindowHandle))"
    if (-not [string]::IsNullOrWhiteSpace($ScreenshotDir)) {
        Save-Screenshot -Path (Join-Path $ScreenshotDir 'task9-settings-window.png')
    }

    # 6. Closing the window hides it to the tray (process stays alive) and it can be re-opened.
    $closeRequested = $primary.CloseMainWindow()
    $hidden = Wait-PrimaryWindowHidden -Process $primary -TimeoutMs 5000
    Assert-True ($closeRequested -and $hidden -and -not $primary.HasExited) "closing the window hides it to the tray and keeps the process running (CloseMainWindow=$closeRequested, handle=$($primary.MainWindowHandle), exited=$($primary.HasExited))"
    $secondShowAgain = Invoke-ChildApp -Arguments '' -TimeoutMs 10000
    Assert-True ($secondShowAgain.Exited -and $secondShowAgain.ExitCode -eq 0) "second normal instance exits with code 0 while the primary is hidden (exit=$($secondShowAgain.ExitCode))"
    $reshown = Wait-PrimaryWindow -Process $primary -TimeoutMs 8000
    Assert-True $reshown "a second normal instance re-opens the hidden settings window (handle=$($primary.MainWindowHandle))"

    # 7. --exit: helper returns 0, the primary shuts down cleanly with exit code 0, no processes remain.
    $exit = Invoke-ExitHelper -TimeoutMs 15000
    Assert-True ($exit.Exited -and $exit.ExitCode -eq 0) "--exit reports 0 after the running instance exits (exit=$($exit.ExitCode), $($exit.ElapsedMs) ms)"
    $primaryExited = $primary.WaitForExit(12000)
    Assert-True $primaryExited "primary instance exits after --exit"
    Assert-True ($primary.ExitCode -eq 0) "primary instance exits with code 0 (exit=$($primary.ExitCode))"
    Start-Sleep -Milliseconds 300
    $leftAfterExit = @(Get-AppProcesses)
    Assert-True ($leftAfterExit.Count -eq 0) "no BTAudioBridge process remains after --exit (count=$($leftAfterExit.Count))"

    # 8. Files and startup sync (only when this session can write the real user-data folder).
    if ($canWriteAppData) {
        $logExists = Test-Path -LiteralPath $logPath -PathType Leaf
        Assert-True $logExists "app.log exists at $logPath"
        $logInfo = Get-Item -LiteralPath $logPath
        $logText = Get-Content -LiteralPath $logPath -Raw -Encoding UTF8
        Assert-True ($logInfo.LastWriteTime -ge $smokeStart.AddSeconds(-2)) "app.log was written during this smoke run (last write $($logInfo.LastWriteTime))"
        Assert-True ($logText -match '蓝牙声桥启动') "app.log contains the startup marker"
        Assert-True ($logText -match '应用已退出') "app.log contains the clean exit marker"
        Assert-True (-not ($logText -match '启动失败|未处理的 UI 异常|未处理的异常')) "app.log contains no startup failure or unhandled exception"

        $settingsExists = Test-Path -LiteralPath $settingsPath -PathType Leaf
        Assert-True $settingsExists "settings.json exists at $settingsPath after exit"
        try {
            $settings = Get-Content -LiteralPath $settingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
            $effectiveStartup = $false
            if (-not $approvedDisabled) {
                $observedRun = Get-RunValue
                $effectiveStartup = ($null -ne $observedRun) -and ($observedRun -ieq $expectedRun)
            }

            Assert-True ([bool]$settings.startWithWindows -eq $effectiveStartup) "settings.json startWithWindows matches the actual startup state ($($settings.startWithWindows) / effective=$effectiveStartup)"
        }
        catch {
            [Console]::Error.WriteLine("[smoke] FAIL  settings.json is not valid JSON: $($_.Exception.Message)")
            $script:Failures.Add('settings.json is not valid JSON')
            throw
        }
    }
    else {
        Skip-Check "app.log / settings.json checks skipped: this session cannot write $appDataDir (low-integrity sandbox). AppLog and JsonSettingsStore are covered by the unit tests; run the smoke in a normal session to verify the real files."
    }

    # 9. Normal (non-minimized) primary launch: the app shows its own window, and --exit stops it.
    $normal = Start-AppProcess -Arguments ''
    $primary = $normal
    $normalShown = Wait-PrimaryWindow -Process $normal -TimeoutMs 8000
    Assert-True ($normalShown -and -not $normal.HasExited) "normal (non-minimized) primary launch shows the settings window (title=[$($normal.MainWindowTitle)], handle=$($normal.MainWindowHandle))"
    $normalExit = Invoke-ExitHelper -TimeoutMs 15000
    Assert-True ($normalExit.Exited -and $normalExit.ExitCode -eq 0) "--exit stops the normally launched instance with helper exit 0 (exit=$($normalExit.ExitCode), $($normalExit.ElapsedMs) ms)"
    $normalExited = $normal.WaitForExit(12000)
    Assert-True $normalExited "normally launched instance exits after --exit"
    Assert-True ($normal.ExitCode -eq 0) "normally launched instance exits with code 0 (exit=$($normal.ExitCode))"
    Start-Sleep -Milliseconds 300
    $leftAfterNormal = @(Get-AppProcesses)
    Assert-True ($leftAfterNormal.Count -eq 0) "no BTAudioBridge process remains after exiting the normally launched instance (count=$($leftAfterNormal.Count))"

    # 10. --exit timeout: with the single-instance mutex held by someone else, the helper waits ~10 s
    #    and returns exit code 2 (the contract uninstall/install scripts rely on).
    if ($SkipExitTimeout) {
        Skip-Check "exit-timeout (exit code 2) check skipped by -SkipExitTimeout"
    }
    else {
        Write-Step "testing --exit timeout (holding $mutexName for ~10 s) ..."
        $heldMutex = New-Object -TypeName System.Threading.Mutex -ArgumentList $true, $mutexName
        $timeout = Invoke-ExitHelper -TimeoutMs 16000
        Assert-True ($timeout.Exited -and $timeout.ExitCode -eq 2) "--exit returns 2 when the running-instance mutex is held and nothing exits (exit=$($timeout.ExitCode), $($timeout.ElapsedMs) ms)"
        Assert-True ($timeout.ElapsedMs -ge 9000 -and $timeout.ElapsedMs -le 14000) "--exit waits about 10 s before timing out ($($timeout.ElapsedMs) ms)"
        $heldMutex.ReleaseMutex()
        $heldMutex.Dispose()
        $heldMutex = $null
    }
}
catch {
    if ($_.Exception.Message -like 'smoke check failed:*') {
        [Console]::Error.WriteLine("[smoke] ERROR: $($_.Exception.Message)")
    }
    else {
        [Console]::Error.WriteLine("[smoke] ERROR: $($_.Exception.Message)")
        Write-Host $_.ScriptStackTrace
    }

    $exitCode = 1
}
finally {
    # Release the timeout-test mutex even if a check threw.
    if ($null -ne $heldMutex) {
        try {
            $heldMutex.ReleaseMutex()
        }
        catch {
            # The mutex may not be owned if creation failed partway.
        }

        try {
            $heldMutex.Dispose()
        }
        catch {
            # Best-effort.
        }

        $heldMutex = $null
    }

    # Never leave a tray process behind: ask the primary (or anything still running) to exit via
    # --exit, wait, and only report a stale process if it refuses to go away. Never force-kill.
    try {
        if ($null -ne $primary) {
            $primary.Refresh()
            if (-not $primary.HasExited) {
                Write-Step "cleanup: primary instance (pid $($primary.Id)) is still running; sending --exit"
                try {
                    Invoke-ExitHelper -TimeoutMs 15000 | Out-Null
                }
                catch {
                    [Console]::Error.WriteLine("[smoke] cleanup: --exit helper failed: $($_.Exception.Message)")
                }

                [void]$primary.WaitForExit(12000)
            }
        }

        Start-Sleep -Milliseconds 300
        $leftover = @(Get-AppProcesses)
        if ($leftover.Count -gt 0) {
            $leftoverIds = ($leftover | ForEach-Object { $_.Id }) -join ', '
            Write-Step "cleanup: process(es) still running ($leftoverIds); sending --exit once more"
            try {
                Invoke-ExitHelper -TimeoutMs 15000 | Out-Null
            }
            catch {
                [Console]::Error.WriteLine("[smoke] cleanup: --exit helper failed: $($_.Exception.Message)")
            }

            $deadline = (Get-Date).AddSeconds(12)
            while ((Get-Date) -lt $deadline -and @(Get-AppProcesses).Count -gt 0) {
                Start-Sleep -Milliseconds 200
            }
        }

        $leftover = @(Get-AppProcesses)
        if ($leftover.Count -gt 0) {
            $leftoverIds = ($leftover | ForEach-Object { $_.Id }) -join ', '
            [Console]::Error.WriteLine("[smoke] ERROR: stale BTAudioBridge process(es) remain after --exit cleanup: $leftoverIds. Stop them manually before rerunning.")
            $script:Failures.Add("stale BTAudioBridge process(es): $leftoverIds")
            $exitCode = 1
        }
    }
    catch {
        [Console]::Error.WriteLine("[smoke] cleanup error: $($_.Exception.Message)")
        $exitCode = 1
    }
}

if ($exitCode -ne 0 -or $script:Failures.Count -gt 0) {
    $failed = ($script:Failures | ForEach-Object { "  - $_" }) -join [Environment]::NewLine
    [Console]::Error.WriteLine("[smoke] FAILED ($($script:PassCount) passed, $($script:Failures.Count) failed, $($script:Skips.Count) skipped)")
    if ($failed) {
        [Console]::Error.WriteLine($failed)
    }

    exit 1
}

Write-Host "[smoke] all checks passed ($($script:PassCount) passed, 0 failed, $($script:Skips.Count) skipped)"
exit 0
