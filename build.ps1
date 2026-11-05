<#
.SYNOPSIS
    Builds, tests and publishes the portable app to dist\SpeedModelingContest.

.DESCRIPTION
    Uses a project-local .NET SDK in tools\dotnet, installing it on first run
    with Microsoft's dotnet-install script (per user, no admin rights, nothing
    added to PATH). The published folder needs nothing installed on contest
    PCs except SOLIDWORKS: .NET Framework 4.8 ships with Windows 10/11.

.PARAMETER Configuration
    Release (default) or Debug.

.PARAMETER SolidWorksApiDir
    Folder holding SolidWorks.Interop.*.dll. Defaults to the local SOLIDWORKS
    install's api\redist folder.

.PARAMETER SkipTests
    Skip the unit tests.

.PARAMETER OutDir
    Where to publish the portable folder. Defaults to dist\SpeedModelingContest.

.EXAMPLE
    .\build.ps1
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',
    [string]$SolidWorksApiDir = 'C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\api\redist',
    [switch]$SkipTests,
    [string]$OutDir
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dotnetDir = Join-Path $root 'tools\dotnet'
$dotnet = Join-Path $dotnetDir 'dotnet.exe'

# Use only the project-local SDK, never one found on PATH.
$env:DOTNET_ROOT = $dotnetDir
$env:DOTNET_MULTILEVEL_LOOKUP = '0'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

if (-not (Test-Path (Join-Path $SolidWorksApiDir 'SolidWorks.Interop.sldworks.dll'))) {
    throw "SolidWorks interop DLLs not found in '$SolidWorksApiDir'. Pass -SolidWorksApiDir <folder containing SolidWorks.Interop.sldworks.dll>."
}

if (-not (Test-Path $dotnet)) {
    Write-Host 'Installing the .NET SDK into tools\dotnet (per user, no admin)...'
    $installer = Join-Path $root 'tools\dotnet-install.ps1'
    if (-not (Test-Path $installer)) {
        New-Item -ItemType Directory -Force (Split-Path $installer) | Out-Null
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installer -UseBasicParsing
    }
    & $installer -Channel 10.0 -InstallDir $dotnetDir -NoPath
}

$common = @('-c', $Configuration, "-p:SolidWorksApiDir=$SolidWorksApiDir", '--nologo')

Write-Host "Building ($Configuration)..."
& $dotnet build (Join-Path $root 'SpeedModelingContest.slnx') @common
if ($LASTEXITCODE) { throw 'Build failed.' }

if (-not $SkipTests) {
    Write-Host 'Running unit tests...'
    & $dotnet test (Join-Path $root 'tests\Smc.Core.Tests\Smc.Core.Tests.csproj') @common --no-build
    if ($LASTEXITCODE) { throw 'Unit tests failed.' }
}

$dist = if ($OutDir) { $OutDir } else { Join-Path $root 'dist\SpeedModelingContest' }
# Publish over the existing folder: the app files are replaced, while events\, data\
# (contest results), logs\ and station.json are kept. Updating a station must never
# lose its results.
Write-Host 'Publishing portable folder...'
& $dotnet publish (Join-Path $root 'src\Smc.App\Smc.App.csproj') @common --no-build -o $dist
if ($LASTEXITCODE) {
    throw "Publish to '$dist' failed. If a SpeedModelingContest.exe started from there is still running, " +
          "close it, or publish elsewhere with -OutDir <folder>."
}

Write-Host ''
Write-Host "Portable app: $dist"
