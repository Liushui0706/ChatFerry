#Requires -Version 5.1
<#
.SYNOPSIS
    Builds ChatFerry and optionally runs the test suite.

.DESCRIPTION
    The solution has no NuGet dependencies, so this works fully offline.

    Note on -m:1: the parallel restore step is flaky on some machines (the
    _GenerateRestoreProjectPathWalk target fails with no error logged when
    several projects restore at once). Building single-node is slower to start
    but deterministic, so this script always passes -m:1.

.PARAMETER Test
    Run the test suite after a successful build.

.PARAMETER Release
    Build the Release configuration instead of Debug.

.PARAMETER Publish
    Also publish a self-contained single-file release for win-x64 into
    artifacts/publish.

.EXAMPLE
    ./build.ps1
    ./build.ps1 -Test
    ./build.ps1 -Release -Test -Publish
#>
[CmdletBinding()]
param(
    [switch]$Test,
    [switch]$Release,
    [switch]$Publish
)

$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$config = if ($Release) { 'Release' } else { 'Debug' }

# Keep every SDK cache inside the repo so a sandboxed or locked-down profile
# still builds, and so the build leaves nothing behind in the user profile.
$env:DOTNET_CLI_HOME = Join-Path $root '.dotnethome'
$env:NUGET_PACKAGES = Join-Path $root '.nuget'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

$solution = Join-Path $root 'ChatFerry.sln'

Write-Host "==> Building $solution ($config)" -ForegroundColor Cyan
dotnet build $solution -c $config -m:1 --nologo
if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE"
}

if ($Test) {
    $testExe = Join-Path $root "tests\ChatFerry.Tests\bin\$config\net10.0-windows\ChatFerry.Tests.exe"

    Write-Host ''
    Write-Host '==> Running tests' -ForegroundColor Cyan
    & $testExe
    if ($LASTEXITCODE -ne 0) {
        throw "Tests failed with exit code $LASTEXITCODE"
    }
}

if ($Publish) {
    $outDir = Join-Path $root 'artifacts\publish'

    Write-Host ''
    Write-Host "==> Publishing self-contained win-x64 to $outDir" -ForegroundColor Cyan
    dotnet publish (Join-Path $root 'src\ChatFerry.App\ChatFerry.App.csproj') `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -m:1 `
        --nologo `
        -o $outDir

    if ($LASTEXITCODE -ne 0) {
        throw "Publish failed with exit code $LASTEXITCODE"
    }

    Write-Host "Published to $outDir" -ForegroundColor Green
}

Write-Host ''
Write-Host 'Done.' -ForegroundColor Green
