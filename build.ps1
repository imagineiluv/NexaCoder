<#
.SYNOPSIS
  Restore, build, test and publish NexaCoder into .\dist.

.EXAMPLE
  .\build.ps1                       # framework-dependent build into .\dist (needs a .NET 8+ runtime to run)
  .\build.ps1 -SkipTests
  .\build.ps1 -SelfContained -Runtime win-x64   # bundles the runtime; the NuGet source must have the runtime packs
  .\build.ps1 -NoAudit              # skip the NuGet vulnerability check (NU1900 on mirrors without audit data)
#>
param(
    [string]$Configuration = 'Release',
    [string]$Output = 'dist',
    [switch]$SkipTests,
    [switch]$SelfContained,
    [string]$Runtime = '',
    [switch]$NoAudit
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

function Invoke-Dotnet {
    param([string[]]$DotnetArgs)
    Write-Host "> dotnet $($DotnetArgs -join ' ')" -ForegroundColor Cyan
    & dotnet @DotnetArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($DotnetArgs[0]) failed with exit code $LASTEXITCODE" }
}

$common = @('-nologo')
if ($NoAudit) { $common += '-p:NuGetAudit=false' }

Invoke-Dotnet (@('restore', 'NexaCoder.sln') + $common)
Invoke-Dotnet (@('build', 'NexaCoder.sln', '-c', $Configuration, '--no-restore') + $common)
if (-not $SkipTests) {
    Invoke-Dotnet (@('test', 'NexaCoder.sln', '-c', $Configuration, '--no-build') + $common)
}

$publish = @('publish', 'src/NexaCoder.Cli/NexaCoder.Cli.csproj', '-c', $Configuration, '-o', $Output) + $common
if ($SelfContained) {
    if (-not $Runtime) { $Runtime = if ($IsLinux) { 'linux-x64' } elseif ($IsMacOS) { 'osx-arm64' } else { 'win-x64' } }
    $publish += @('-r', $Runtime, '--self-contained', 'true')
} elseif ($Runtime) {
    $publish += @('-r', $Runtime, '--self-contained', 'false')
}
Invoke-Dotnet $publish

Copy-Item nexacoder.example.json (Join-Path $Output 'nexacoder.example.json') -Force
$exe = if (Test-Path (Join-Path $Output 'nexacoder.exe')) { 'nexacoder.exe' } else { 'nexacoder' }
Write-Host ''
Write-Host "Done: $((Resolve-Path $Output).Path)\$exe" -ForegroundColor Green
Write-Host "  Add that folder to PATH, then run 'nexacoder ping' and 'nexacoder toolcheck' in a repository."
