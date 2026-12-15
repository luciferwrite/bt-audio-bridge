[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [switch]$SkipZip
)

# Builds the solution, publishes BTAudioBridge as a self-contained win-x64 app into
# dist\BTAudioBridge, adds Install.cmd/Uninstall.cmd/scripts\install.ps1/scripts\uninstall.ps1 plus the
# LICENSE, THIRD_PARTY_NOTICES.md and README.md documents to the package root and creates
# dist\BTAudioBridge-<version>-win-x64.zip (currently 1.1.0).
#
# The output layout (and the zip's top-level folder) is:
#   BTAudioBridge-<version>-win-x64\ (currently 1.1.0)
#     BTAudioBridge.exe, Assets\app.ico, runtime, NAudio*.dll, ...
#     Install.cmd, Uninstall.cmd, scripts\install.ps1, scripts\uninstall.ps1
#     LICENSE, THIRD_PARTY_NOTICES.md, README.md   (MIT notices and documentation ship with the app)
# Extract the zip and run Install.cmd; Install.cmd calls scripts\install.ps1 relative to its own folder.
#
# The script calls scripts\build.ps1 first, so it picks up the same toolchain as the other scripts:
# a local SDK/NuGet feed under an ancestor .tools folder (or BTAUDIO_TOOLS), with a normal dotnet on
# PATH as the fallback. A win-x64 restore is required before publish because the solution build only
# restores the non-RID assets; runtime packs for win-x64 must be available from the configured NuGet
# source (nuget.org when online, or .tools\nuget-feed offline).

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Handle native command exit codes explicitly instead of relying on host preferences.
$PSNativeCommandUseErrorActionPreference = $false

function Fail {
    param([string]$Message)
    [Console]::Error.WriteLine("ERROR: $Message")
    exit 1
}

function Write-Step {
    param([string]$Message)
    Write-Host "[publish] $Message"
}

function Find-NuGetConfig {
    param([string]$RepoRoot)

    if (-not [string]::IsNullOrWhiteSpace($env:BTAUDIO_TOOLS)) {
        $explicit = $env:BTAUDIO_TOOLS.Trim()
        $candidate = Join-Path $explicit 'NuGet.Config'
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return (Join-Path (Resolve-Path -LiteralPath $explicit).Path 'NuGet.Config')
        }
        return $null
    }

    # build.ps1 discovers the local toolchain by walking ancestors; mirror that for the NuGet config so
    # the win-x64 restore uses the same feed as the solution restore.
    $current = (Get-Item -LiteralPath $RepoRoot).FullName
    while ($true) {
        $candidate = Join-Path $current '.tools\NuGet.Config'
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return $candidate
        }

        $parent = Split-Path -Parent $current
        if ([string]::IsNullOrEmpty($parent) -or $parent -eq $current) {
            return $null
        }

        $current = $parent
    }
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$buildScript = Join-Path $PSScriptRoot 'build.ps1'
$appProject = Join-Path $repoRoot 'src\BTAudioBridge\BTAudioBridge.csproj'
$iconSource = Join-Path $repoRoot 'src\BTAudioBridge\Assets\app.ico'
$distDir = Join-Path $repoRoot 'dist'
$publishDir = Join-Path $distDir 'BTAudioBridge'

foreach ($required in @($buildScript, $appProject, $iconSource)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        Fail "Required file not found: $required. Run this script from a checkout of the BTAudioBridge repository (scripts\publish.ps1)."
    }
}

if ([string]::IsNullOrWhiteSpace($Configuration)) {
    Fail 'Configuration must not be empty.'
}

# The package/zip name carries the app version; read it from the single source of truth (the app
# project) instead of hard-coding 1.0.0 in two places.
$projectText = Get-Content -LiteralPath $appProject -Raw -Encoding UTF8
$versionMatch = [regex]::Match($projectText, '<Version>\s*([^<\s]+)\s*</Version>')
if (-not $versionMatch.Success) {
    Fail "Could not read <Version> from $appProject; cannot name the package zip."
}

$version = $versionMatch.Groups[1].Value
$zipRootName = "BTAudioBridge-$version-win-x64"
$zipPath = Join-Path $distDir ("$zipRootName.zip")
$listingPath = Join-Path $distDir ("$zipRootName.zip.contents.txt")

Write-Step "version: $version"
Write-Step "repo: $repoRoot"

# 1. Build the whole solution in Release. This also resolves the local .tools toolchain and sets
#    DOTNET_ROOT/NUGET_PACKAGES/APPDATA/LOCALAPPDATA for this process (the same pattern as test.ps1).
Write-Step "building solution ($Configuration) ..."
& $buildScript -Configuration $Configuration
if ($LASTEXITCODE -ne 0) {
    Fail "Build failed with exit code $LASTEXITCODE; publish was not run."
}

$dotnet = 'dotnet'
if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) {
    $localSdk = Join-Path $env:DOTNET_ROOT 'dotnet.exe'
    if (Test-Path -LiteralPath $localSdk -PathType Leaf) {
        $dotnet = $localSdk
    }
}

if ($dotnet -eq 'dotnet') {
    $command = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $command) {
        Fail 'No .NET SDK found after the build. Put a local SDK at <ancestor>\.tools\dotnet\dotnet.exe, set BTAUDIO_TOOLS, or install the .NET 10 SDK on PATH.'
    }

    $dotnet = $command.Source
}

$nugetConfig = Find-NuGetConfig -RepoRoot $repoRoot
if ($null -ne $nugetConfig) {
    Write-Step "NuGet config: $nugetConfig"
}
else {
    Write-Step 'NuGet config: default (nuget.org / user configuration)'
}

if (-not (Test-Path -LiteralPath $distDir -PathType Container)) {
    New-Item -ItemType Directory -Path $distDir -Force | Out-Null
}

if (Test-Path -LiteralPath $publishDir) {
    Write-Step "cleaning previous publish output: $publishDir"
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}

# Remove the previous zip/listing too, so dist never contains a stale package when this run fails or
# -SkipZip is used.
foreach ($staleArtifact in @($zipPath, $listingPath)) {
    if (Test-Path -LiteralPath $staleArtifact) {
        Remove-Item -LiteralPath $staleArtifact -Force
    }
}

# 2. Restore the app with the win-x64 RID, then publish self-contained. -m:1 and
#    -p:UseSharedCompilation=false keep this working in environments where named pipes are blocked
#    (see build.ps1); both are harmless in a normal environment.
$restoreArgs = @('restore', $appProject, '-r', 'win-x64', '-m:1')
if ($null -ne $nugetConfig) {
    $restoreArgs += @('--configfile', $nugetConfig)
}

Write-Step 'restoring win-x64 assets ...'
& $dotnet @restoreArgs
if ($LASTEXITCODE -ne 0) {
    Fail "dotnet restore (win-x64) failed with exit code $LASTEXITCODE. Check the NuGet source and that the win-x64 runtime packs (Microsoft.NETCore.App.Runtime.win-x64, Microsoft.WindowsDesktop.App.Runtime.win-x64, ...) are available."
}

$publishArgs = @(
    'publish', $appProject,
    '-c', $Configuration,
    '-r', 'win-x64',
    '--self-contained', 'true',
    '--no-restore',
    '-m:1',
    '-p:UseSharedCompilation=false',
    '-p:SatelliteResourceLanguages=zh-Hans',
    '-o', $publishDir
)

Write-Step "publishing self-contained win-x64 ($Configuration) ..."
& $dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    Fail "dotnet publish failed with exit code $LASTEXITCODE."
}

if (-not (Test-Path -LiteralPath $publishDir -PathType Container)) {
    Fail "Publish directory was not created: $publishDir"
}

# 3. Add the package entry points and notices/docs. Install.cmd/Uninstall.cmd sit at the package root
#    and call scripts\<name>.ps1 relative to themselves; install.ps1 copies Uninstall.cmd plus
#    scripts\uninstall.ps1 into the install directory so the installed app can uninstall itself, and
#    copies the notices/docs as part of the payload (MIT compliance: NAudio and the .NET runtime ship
#    in this package, so LICENSE/THIRD_PARTY_NOTICES.md must be in the package and the install dir).
$packageSources = @(
    @{ Source = 'Install.cmd'; Destination = 'Install.cmd' },
    @{ Source = 'Uninstall.cmd'; Destination = 'Uninstall.cmd' },
    @{ Source = 'scripts\install.ps1'; Destination = 'scripts\install.ps1' },
    @{ Source = 'scripts\uninstall.ps1'; Destination = 'scripts\uninstall.ps1' },
    @{ Source = 'LICENSE'; Destination = 'LICENSE' },
    @{ Source = 'THIRD_PARTY_NOTICES.md'; Destination = 'THIRD_PARTY_NOTICES.md' },
    @{ Source = 'README.md'; Destination = 'README.md' }
)

foreach ($item in $packageSources) {
    $sourcePath = Join-Path $repoRoot $item.Source
    if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) {
        Fail "Required package file not found in the repository: $sourcePath"
    }

    $destinationPath = Join-Path $publishDir $item.Destination
    $destinationParent = Split-Path -Parent $destinationPath
    if (-not (Test-Path -LiteralPath $destinationParent -PathType Container)) {
        New-Item -ItemType Directory -Path $destinationParent -Force | Out-Null
    }

    Copy-Item -LiteralPath $sourcePath -Destination $destinationPath -Force
}

# 3a. The packaged installer scripts contain Chinese literals and must keep a UTF-8 BOM: Windows
#     PowerShell 5.1 reads BOM-less scripts as ANSI, which garbles the literals and makes the script
#     fail to parse (a real user hit this after a comment-only edit stripped the BOM). Fail the publish
#     instead of shipping an unparseable installer.
foreach ($bomScript in @('scripts\install.ps1', 'scripts\uninstall.ps1')) {
    $bomPath = Join-Path $repoRoot $bomScript
    $bomBytes = [System.IO.File]::ReadAllBytes($bomPath)
    if ($bomBytes.Length -lt 3 -or $bomBytes[0] -ne 0xEF -or $bomBytes[1] -ne 0xBB -or $bomBytes[2] -ne 0xBF) {
        Fail "PowerShell script must be saved as UTF-8 with BOM for Windows PowerShell 5.1: $bomPath"
    }
}

# 4. Validate the publish output before zipping: exe, icon, NAudio, self-contained runtime, scripts and
#    the MIT notices/documentation.
function Assert-PublishFile {
    param([string]$RelativePath, [string]$Description)
    $path = Join-Path $publishDir $RelativePath
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        Fail "Publish output is incomplete: missing $Description ('$RelativePath') in $publishDir."
    }

    $length = (Get-Item -LiteralPath $path).Length
    if ($length -le 0) {
        Fail "Publish output is incomplete: $Description ('$RelativePath') is empty."
    }
}

Assert-PublishFile -RelativePath 'BTAudioBridge.exe' -Description 'application executable'
Assert-PublishFile -RelativePath 'BTAudioBridge.dll' -Description 'application assembly'
Assert-PublishFile -RelativePath 'BTAudioBridge.Core.dll' -Description 'core library'
Assert-PublishFile -RelativePath 'BTAudioBridge.runtimeconfig.json' -Description 'runtime config'
Assert-PublishFile -RelativePath 'BTAudioBridge.deps.json' -Description 'dependency manifest'
Assert-PublishFile -RelativePath 'Assets\app.ico' -Description 'application icon (tray/window/shortcut)'
Assert-PublishFile -RelativePath 'NAudio.Wasapi.dll' -Description 'NAudio WASAPI assembly (Core Audio access)'
Assert-PublishFile -RelativePath 'NAudio.Core.dll' -Description 'NAudio Core assembly'
Assert-PublishFile -RelativePath 'coreclr.dll' -Description 'self-contained .NET runtime (coreclr)'
Assert-PublishFile -RelativePath 'hostfxr.dll' -Description 'self-contained .NET host (hostfxr)'
Assert-PublishFile -RelativePath 'hostpolicy.dll' -Description 'self-contained .NET host policy'
Assert-PublishFile -RelativePath 'System.Private.CoreLib.dll' -Description 'self-contained base class library'
foreach ($scriptFile in @('Install.cmd', 'Uninstall.cmd', 'scripts\install.ps1', 'scripts\uninstall.ps1')) {
    Assert-PublishFile -RelativePath $scriptFile -Description 'package installer/uninstaller'
}

foreach ($docFile in @('LICENSE', 'THIRD_PARTY_NOTICES.md', 'README.md')) {
    Assert-PublishFile -RelativePath $docFile -Description 'package license/notices/documentation'
}

$sourceIconHash = (Get-FileHash -LiteralPath $iconSource -Algorithm SHA256).Hash
$publishedIconHash = (Get-FileHash -LiteralPath (Join-Path $publishDir 'Assets\app.ico') -Algorithm SHA256).Hash
if ($sourceIconHash -ne $publishedIconHash) {
    Fail "Published Assets\app.ico does not match src\BTAudioBridge\Assets\app.ico."
}

# The notices/docs must be the exact repository copies (compliance: the package ships NAudio and the
# .NET runtime under MIT, so the published LICENSE/THIRD_PARTY_NOTICES.md must not drift).
foreach ($docFile in @('LICENSE', 'THIRD_PARTY_NOTICES.md', 'README.md')) {
    $repositoryHash = (Get-FileHash -LiteralPath (Join-Path $repoRoot $docFile) -Algorithm SHA256).Hash
    $publishedHash = (Get-FileHash -LiteralPath (Join-Path $publishDir $docFile) -Algorithm SHA256).Hash
    if ($repositoryHash -ne $publishedHash) {
        Fail "Published $docFile does not match the repository copy."
    }
}

$runtimeConfigPath = Join-Path $publishDir 'BTAudioBridge.runtimeconfig.json'
$runtimeConfigText = Get-Content -LiteralPath $runtimeConfigPath -Raw -Encoding UTF8
if ($runtimeConfigText -notmatch '"includedFrameworks"') {
    Fail "Publish output does not look self-contained: $runtimeConfigPath has no 'includedFrameworks' (a framework-dependent publish would require .NET on the target machine)."
}

$depsText = Get-Content -LiteralPath (Join-Path $publishDir 'BTAudioBridge.deps.json') -Raw -Encoding UTF8
if (($depsText -notmatch 'NAudio\.Wasapi') -or ($depsText -notmatch 'NAudio\.Core')) {
    Fail 'Publish dependency manifest does not reference NAudio.Wasapi/NAudio.Core; the self-contained package would fail at runtime.'
}

$exeInfo = (Get-Item -LiteralPath (Join-Path $publishDir 'BTAudioBridge.exe')).VersionInfo
Write-Step "exe: FileVersion=$($exeInfo.FileVersion), ProductVersion=$($exeInfo.ProductVersion), Product=$($exeInfo.ProductName)"

$publishFiles = @(Get-ChildItem -LiteralPath $publishDir -Recurse -File)
$publishBytes = ($publishFiles | Measure-Object Length -Sum).Sum
Write-Step ("publish output: {0} files, {1:N1} MB at {2}" -f $publishFiles.Count, ($publishBytes / 1MB), $publishDir)

if ($SkipZip) {
    Write-Step 'skipping zip creation (-SkipZip).'
    Write-Step 'publish succeeded (package folder only).'
    exit 0
}

# 5. Create the zip with a single versioned top-level folder so extracting it does not scatter files.
#    System.IO.Compression is used instead of Compress-Archive: it gives deterministic entry names,
#    reports compressed sizes and avoids PowerShell 5.1's slow/limited archive cmdlet.
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

$publishRoot = (Get-Item -LiteralPath $publishDir).FullName.TrimEnd([char]'\')
$zipFiles = @(Get-ChildItem -LiteralPath $publishDir -Recurse -File | Sort-Object FullName)
$archive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in $zipFiles) {
        $relative = $file.FullName.Substring($publishRoot.Length).TrimStart([char]'\').Replace('\', '/')
        $entryName = "$zipRootName/$relative"
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $archive,
            $file.FullName,
            $entryName,
            [System.IO.Compression.CompressionLevel]::Optimal)
    }
}
catch {
    $archive.Dispose()
    if (Test-Path -LiteralPath $zipPath) {
        Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue
    }

    Fail "Failed to create $zipPath : $($_.Exception.Message)"
}
finally {
    try {
        $archive.Dispose()
    }
    catch {
        # Already disposed in the catch path; disposing again is harmless.
    }
}

# 6. Verify the zip itself: entry count/size, the required payload entries, and a complete listing.
function Assert-ZipEntry {
    param([string[]]$EntryNames, [string]$EntryName, [string]$Description)
    if (-not ($EntryNames -contains $EntryName)) {
        Fail "Zip is incomplete: missing $Description ('$EntryName') in $zipPath."
    }
}

$readArchive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    $entries = @($readArchive.Entries | Sort-Object FullName)
    $entryNames = @($entries | ForEach-Object { $_.FullName })
    $uncompressedBytes = ($entries | Measure-Object Length -Sum).Sum
    $compressedBytes = ($entries | Measure-Object CompressedLength -Sum).Sum

    foreach ($requiredEntry in @(
            "$zipRootName/BTAudioBridge.exe",
            "$zipRootName/BTAudioBridge.dll",
            "$zipRootName/BTAudioBridge.runtimeconfig.json",
            "$zipRootName/Assets/app.ico",
            "$zipRootName/NAudio.Wasapi.dll",
            "$zipRootName/NAudio.Core.dll",
            "$zipRootName/coreclr.dll",
            "$zipRootName/hostfxr.dll",
            "$zipRootName/Install.cmd",
            "$zipRootName/Uninstall.cmd",
            "$zipRootName/scripts/install.ps1",
            "$zipRootName/scripts/uninstall.ps1",
            "$zipRootName/LICENSE",
            "$zipRootName/THIRD_PARTY_NOTICES.md",
            "$zipRootName/README.md")) {
        Assert-ZipEntry -EntryNames $entryNames -EntryName $requiredEntry -Description 'required package file'
    }

    if ($entries.Count -ne $publishFiles.Count) {
        Fail "Zip entry count ($($entries.Count)) does not match publish file count ($($publishFiles.Count))."
    }

    # Persist the complete entry list next to the zip and print a compact summary (root files plus
    # per-folder counts) to the console.
    $listing = New-Object System.Collections.Generic.List[string]
    foreach ($entry in $entries) {
        $listing.Add(('{0,12}  {1,12}  {2}' -f $entry.Length, $entry.CompressedLength, $entry.FullName))
    }

    [System.IO.File]::WriteAllLines($listingPath, $listing.ToArray(), (New-Object System.Text.UTF8Encoding($false)))

    $rootFiles = @($entries | Where-Object { $_.FullName.Substring($zipRootName.Length + 1) -notmatch '/' })
    $subDirs = @($entries | Where-Object { $_.FullName.Substring($zipRootName.Length + 1) -match '/' } |
            ForEach-Object { ($_.FullName.Substring($zipRootName.Length + 1) -split '/')[0] } |
            Group-Object | Sort-Object Name)

    $zipInfo = Get-Item -LiteralPath $zipPath
    Write-Step ("zip: {0} ({1:N1} MB; {2} entries; {3:N1} MB uncompressed -> {4:N1} MB compressed)" -f `
            $zipPath, ($zipInfo.Length / 1MB), $entries.Count, ($uncompressedBytes / 1MB), ($compressedBytes / 1MB))
    Write-Step "zip root folder: $zipRootName/"
    Write-Step "zip root files ($($rootFiles.Count)):"
    foreach ($entry in $rootFiles) {
        Write-Host ("  {0}  ({1})" -f $entry.FullName.Substring($zipRootName.Length + 1), $entry.Length)
    }

    Write-Step "zip subfolders ($($subDirs.Count)):"
    foreach ($group in $subDirs) {
        Write-Host ("  {0}/  ({1} files)" -f $group.Name, $group.Count)
    }

    Write-Step "full entry list: $listingPath"
}
finally {
    $readArchive.Dispose()
}

Write-Step 'publish succeeded.'
Write-Step "package: $publishDir"
Write-Step "zip: $zipPath"
exit 0
