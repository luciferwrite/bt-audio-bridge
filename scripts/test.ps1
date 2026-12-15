[CmdletBinding()]
param(
    [string]$Filter,
    [string]$Configuration = 'Release'
)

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
$testProject = Join-Path $repoRoot 'tests\BTAudioBridge.Tests\BTAudioBridge.Tests.csproj'

if (-not (Test-Path -LiteralPath $buildScript -PathType Leaf)) {
    Fail "Build script not found: $buildScript"
}

if (-not (Test-Path -LiteralPath $testProject -PathType Leaf)) {
    Fail "Test project not found: $testProject. Run this script from a checkout of the BTAudioBridge repository (scripts\test.ps1)."
}

if ([string]::IsNullOrWhiteSpace($Configuration)) {
    Fail 'Configuration must not be empty.'
}

# build.ps1 resolves the toolchain, configures DOTNET_ROOT/NUGET_PACKAGES/etc. for this
# process, restores, and builds. Its environment changes stay in effect for the run below.
& $buildScript -Configuration $Configuration
if ($LASTEXITCODE -ne 0) {
    Fail "Build failed with exit code $LASTEXITCODE; tests were not run."
}

$dotnet = 'dotnet'
if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) {
    $localSdk = Join-Path $env:DOTNET_ROOT 'dotnet.exe'
    if (Test-Path -LiteralPath $localSdk -PathType Leaf) {
        $dotnet = $localSdk
    }
}

$runArgs = @('run', '--project', $testProject, '-c', $Configuration, '--no-build')
if (-not [string]::IsNullOrWhiteSpace($Filter)) {
    Write-Host "[test] running tests ($Configuration, filter: $Filter) ..."
    $runArgs += @('--', $Filter)
}
else {
    Write-Host "[test] running all tests ($Configuration) ..."
}

& $dotnet @runArgs
$exitCode = $LASTEXITCODE
if ($exitCode -ne 0) {
    [Console]::Error.WriteLine("ERROR: Tests failed with exit code $exitCode.")
    exit $exitCode
}

exit 0
