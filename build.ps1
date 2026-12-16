<#
.SYNOPSIS
  Restore, build, test and publish NexaCoder into .\dist.

.DESCRIPTION
  NexaCoder targets .NET Framework 4.8, which Windows 10 (1903+) and Windows 11 already have:
  copy .\dist to any such PC and run nexacoder.exe, no runtime to install.
  Building needs the dotnet CLI (SDK 5.0 or later) or Visual Studio 2019 16.8+ / 2022+.

.EXAMPLE
  .\build.ps1                 # restore, build, test, publish into .\dist
  .\build.ps1 -SkipTests
  .\build.ps1 -Vs2019Check    # compile with the Visual Studio 2019 C# compiler (Roslyn 3.11) to catch C# 10+ syntax
  .\build.ps1 -NoAudit        # skip the NuGet vulnerability check (NU1900 on mirrors without audit data)
#>
param(
    [string]$Configuration = 'Release',
    [string]$Output = 'dist',
    [switch]$SkipTests,
    [switch]$Vs2019Check,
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
# The VS 2019 compiler comes from the Microsoft.Net.Compilers.Toolset 3.11.0 package (it must be on the NuGet source).
if ($Vs2019Check) { $common += '-p:Vs2019Compiler=true' }

Invoke-Dotnet (@('restore', 'NexaCoder.sln') + $common)
# --no-incremental: compile everything again, so -Vs2019Check really checks every file.
Invoke-Dotnet (@('build', 'NexaCoder.sln', '-c', $Configuration, '--no-restore', '--no-incremental') + $common)
if (-not $SkipTests) {
    Invoke-Dotnet (@('test', 'NexaCoder.sln', '-c', $Configuration, '--no-build') + $common)
}
Invoke-Dotnet (@('publish', 'src/NexaCoder.Cli/NexaCoder.Cli.csproj', '-c', $Configuration, '-o', $Output, '--no-build') + $common)

Copy-Item nexacoder.example.json (Join-Path $Output 'nexacoder.example.json') -Force
# API documentation of the packages (several MB); nothing reads it at run time.
Get-ChildItem $Output -Filter *.xml | Remove-Item -Force
Write-Host ''
Write-Host "Done: $((Resolve-Path $Output).Path)\nexacoder.exe" -ForegroundColor Green
Write-Host "  Copy that folder to the target PC (Windows 10/11, nothing to install), add it to PATH,"
Write-Host "  then run 'nexacoder ping' and 'nexacoder toolcheck' in a repository."
