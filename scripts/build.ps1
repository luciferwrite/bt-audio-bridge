[CmdletBinding()]
param(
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

function Find-ToolsRoot {
    param([string]$RepoRoot)

    if (-not [string]::IsNullOrWhiteSpace($env:BTAUDIO_TOOLS)) {
        $explicit = $env:BTAUDIO_TOOLS.Trim()
        if (-not (Test-Path -LiteralPath $explicit -PathType Container)) {
            Fail "BTAUDIO_TOOLS is set to '$explicit', but that directory does not exist."
        }
        $resolved = (Resolve-Path -LiteralPath $explicit).Path
        $sdk = Join-Path $resolved 'dotnet\dotnet.exe'
        $config = Join-Path $resolved 'NuGet.Config'
        if (-not (Test-Path -LiteralPath $sdk -PathType Leaf) -and -not (Test-Path -LiteralPath $config -PathType Leaf)) {
            Fail "BTAUDIO_TOOLS='$resolved' contains neither 'dotnet\dotnet.exe' nor 'NuGet.Config'."
        }
        return $resolved
    }

    # Walk from the repository root up to the drive root looking for a local .tools directory.
    $current = (Get-Item -LiteralPath $RepoRoot).FullName
    while ($true) {
        $candidate = Join-Path $current '.tools'
        $hasSdk = Test-Path -LiteralPath (Join-Path $candidate 'dotnet\dotnet.exe') -PathType Leaf
        $hasConfig = Test-Path -LiteralPath (Join-Path $candidate 'NuGet.Config') -PathType Leaf
        if ($hasSdk -or $hasConfig) {
            return $candidate
        }
        $parent = Split-Path -Parent $current
        if ([string]::IsNullOrEmpty($parent) -or $parent -eq $current) {
            return $null
        }
        $current = $parent
    }
}

function Initialize-DotNet {
    param([string]$RepoRoot)

    $toolsRoot = Find-ToolsRoot -RepoRoot $RepoRoot
    $nugetConfig = $null

    if ($null -ne $toolsRoot) {
        $localSdk = Join-Path $toolsRoot 'dotnet\dotnet.exe'
        if (Test-Path -LiteralPath $localSdk -PathType Leaf) {
            $env:DOTNET_ROOT = Join-Path $toolsRoot 'dotnet'
            $env:DOTNET_CLI_HOME = Join-Path $toolsRoot 'dotnet-home'
            $env:NUGET_PACKAGES = Join-Path $toolsRoot 'nuget'
            $env:APPDATA = Join-Path $toolsRoot 'appdata\Roaming'
            $env:LOCALAPPDATA = Join-Path $toolsRoot 'appdata\Local'
            $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
            $env:DOTNET_NOLOGO = '1'
            $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

            foreach ($dir in @($env:DOTNET_CLI_HOME, $env:NUGET_PACKAGES, $env:APPDATA, $env:LOCALAPPDATA)) {
                if (-not (Test-Path -LiteralPath $dir -PathType Container)) {
                    New-Item -ItemType Directory -Path $dir -Force | Out-Null
                }
            }

            $candidateConfig = Join-Path $toolsRoot 'NuGet.Config'
            if (Test-Path -LiteralPath $candidateConfig -PathType Leaf) {
                $nugetConfig = $candidateConfig
            }

            Write-Host "[build] toolchain: local .tools at $toolsRoot"
            return [pscustomobject]@{ DotNet = $localSdk; NuGetConfig = $nugetConfig }
        }

        Write-Host "[build] '$toolsRoot' has no dotnet\dotnet.exe; falling back to dotnet on PATH."
    }

    $command = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $command) {
        Fail "No .NET SDK found. Put a local SDK at '<ancestor>\.tools\dotnet\dotnet.exe', set BTAUDIO_TOOLS to a tools directory, or install the .NET 10 SDK on PATH."
    }

    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'

    if ($null -ne $toolsRoot) {
        $candidateConfig = Join-Path $toolsRoot 'NuGet.Config'
        if (Test-Path -LiteralPath $candidateConfig -PathType Leaf) {
            $nugetConfig = $candidateConfig
        }
    }

    Write-Host "[build] toolchain: $($command.Source) (PATH)"
    return [pscustomobject]@{ DotNet = $command.Source; NuGetConfig = $nugetConfig }
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $repoRoot 'BTAudioBridge.slnx'
$coreProject = Join-Path $repoRoot 'src\BTAudioBridge.Core\BTAudioBridge.Core.csproj'
$testProject = Join-Path $repoRoot 'tests\BTAudioBridge.Tests\BTAudioBridge.Tests.csproj'

foreach ($required in @($solution, $coreProject, $testProject)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        Fail "Required file not found: $required. Run this script from a checkout of the BTAudioBridge repository (scripts\build.ps1)."
    }
}

if ([string]::IsNullOrWhiteSpace($Configuration)) {
    Fail 'Configuration must not be empty.'
}

$toolchain = Initialize-DotNet -RepoRoot $repoRoot

# Single-node MSBuild and out-of-process compiler server disabled: both rely on named
# pipes, which are blocked in restricted environments (multi-node restore otherwise fails
# with no diagnostic, and the compiler server adds a failed-connect delay per compile).
$restoreArgs = @('restore', $solution, '-m:1')
if ($null -ne $toolchain.NuGetConfig) {
    $restoreArgs += @('--configfile', $toolchain.NuGetConfig)
}

Write-Host "[build] restoring packages ($Configuration) ..."
& $toolchain.DotNet @restoreArgs
if ($LASTEXITCODE -ne 0) {
    Fail "dotnet restore failed with exit code $LASTEXITCODE. Check the NuGet source (local NuGet.Config or default configuration) and that packages are available."
}

Write-Host "[build] building solution ($Configuration) ..."
$buildArgs = @('build', $solution, '-c', $Configuration, '--no-restore', '-m:1', '-p:UseSharedCompilation=false')
& $toolchain.DotNet @buildArgs
if ($LASTEXITCODE -ne 0) {
    Fail "dotnet build failed with exit code $LASTEXITCODE."
}

Write-Host "[build] build succeeded ($Configuration)."
exit 0
