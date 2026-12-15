Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Handle native command exit codes explicitly instead of relying on host preferences.
$PSNativeCommandUseErrorActionPreference = $false

function Fail {
    param([string]$Message)
    [Console]::Error.WriteLine("ERROR: $Message")
    exit 1
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$buildScript = Join-Path $PSScriptRoot 'build.ps1'
$probeProject = Join-Path $repoRoot 'tools\AudioProbe\AudioProbe.csproj'
$configuration = 'Release'

if (-not (Test-Path -LiteralPath $buildScript -PathType Leaf)) {
    Fail "Build script not found: $buildScript"
}

if (-not (Test-Path -LiteralPath $probeProject -PathType Leaf)) {
    Fail "Probe project not found: $probeProject. Run this script from a checkout of the BTAudioBridge repository (scripts\run-probe.ps1)."
}

# build.ps1 resolves the local SDK/NuGet environment (or falls back to PATH), restores, and builds
# the solution - including AudioProbe. Its environment changes stay in effect for the run below, and
# its single-node/compiler-server flags avoid the named pipes restricted in this sandbox. The probe
# itself is launched with --no-build so no extra MSBuild process is started here.
& $buildScript -Configuration $configuration
if ($LASTEXITCODE -ne 0) {
    Fail "Build failed with exit code $LASTEXITCODE; probe was not run."
}

$dotnet = 'dotnet'
if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) {
    $localSdk = Join-Path $env:DOTNET_ROOT 'dotnet.exe'
    if (Test-Path -LiteralPath $localSdk -PathType Leaf) {
        $dotnet = $localSdk
    }
}

# Everything after the script name is forwarded to AudioProbe unchanged (for example --list or
# --set-volume REDMI 25). The script has no param block on purpose: --list must not be parsed as a
# PowerShell parameter.
$probeArgs = @($args)
Write-Host "[probe] running AudioProbe ($configuration) ..."
$runArgs = @('run', '--project', $probeProject, '-c', $configuration, '--no-build', '--') + $probeArgs
& $dotnet @runArgs
$exitCode = $LASTEXITCODE
if ($exitCode -ne 0) {
    [Console]::Error.WriteLine("ERROR: AudioProbe exited with code $exitCode.")
    exit $exitCode
}

exit 0
