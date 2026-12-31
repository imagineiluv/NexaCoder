<#
.SYNOPSIS
  Restore, build, test and copy NexaCoder into .\dist.

.DESCRIPTION
  NexaCoder targets .NET Framework 4.8, which Windows 10 (1903+) and Windows 11 already have:
  copy .\dist to any such PC and run nexacoder.exe (or nexacoder-desktop.exe), no runtime to install.

  Building needs the MSBuild of Visual Studio 2019 16.8+ or 2022+ (or Build Tools for Visual Studio) and the
  .NET Framework 4.8 targeting pack. No .NET SDK: the projects are classic (non-SDK) .csproj files, which
  Visual Studio 2019 loads whatever .NET SDKs the PC has. The dotnet CLI cannot build them (it lacks the NuGet
  package resolution of classic projects), but 'dotnet test' can run the tests when Visual Studio has no vstest.

.EXAMPLE
  .\build.ps1                 # restore, build, test, copy into .\dist
  .\build.ps1 -SkipTests
  .\build.ps1 -TestFilter EditorTests   # only the tests whose full name contains EditorTests (a class or method)
  .\build.ps1 -Vs2019Check    # compile with the Visual Studio 2019 C# compiler (Roslyn 3.11) to catch C# 10+ syntax
  .\build.ps1 -NoAudit        # skip the NuGet vulnerability check (NU1900 on mirrors without audit data)
  .\build.ps1 -MSBuild 'C:\Program Files (x86)\Microsoft Visual Studio\2019\Professional\MSBuild\Current\Bin\MSBuild.exe'
#>
param(
    [string]$Configuration = 'Release',
    [string]$Output = 'dist',
    [switch]$SkipTests,
    # Run only the tests whose full name (namespace.class.method) contains this text.
    [string]$TestFilter,
    [switch]$Vs2019Check,
    [switch]$NoAudit,
    # MSBuild.exe to use. Default: the newest Visual Studio (or Build Tools) that has MSBuild, found with vswhere.
    [string]$MSBuild
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'

# A file inside the newest Visual Studio instance that has it.
function Find-VsFile([string]$Pattern, [string]$Requires) {
    if (-not (Test-Path $vswhere)) { return $null }
    foreach ($scope in @('-latest', '-all')) {
        $vsArgs = @($scope, '-prerelease', '-products', '*')
        if ($Requires) { $vsArgs += @('-requires', $Requires) }
        $found = & $vswhere @vsArgs -find $Pattern 2>$null | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
        if ($found) { return $found }
    }
    return $null
}

function Invoke-Tool([string]$Exe, [string[]]$ToolArgs) {
    Write-Host "> $(Split-Path $Exe -Leaf) $($ToolArgs -join ' ')" -ForegroundColor Cyan
    & $Exe @ToolArgs
    if ($LASTEXITCODE -ne 0) { throw "$(Split-Path $Exe -Leaf) failed with exit code $LASTEXITCODE" }
}

if (-not $MSBuild) { $MSBuild = Find-VsFile 'MSBuild\**\Bin\MSBuild.exe' 'Microsoft.Component.MSBuild' }
if (-not $MSBuild) {
    $onPath = Get-Command MSBuild.exe -ErrorAction SilentlyContinue
    if ($onPath) { $MSBuild = $onPath.Source }
}
if (-not $MSBuild) {
    throw ("MSBuild.exe not found. Install Visual Studio 2019 16.8+ or 2022 with the '.NET desktop development' workload " +
        "(or Build Tools for Visual Studio with '.NET desktop build tools'), or pass -MSBuild <path to MSBuild.exe>.")
}
Write-Host "MSBuild: $MSBuild"

$common = @('-nologo', '-verbosity:minimal', "-p:Configuration=$Configuration")
if ($NoAudit) { $common += '-p:NuGetAudit=false' }
# The VS 2019 compiler comes from the Microsoft.Net.Compilers.Toolset 3.11.0 package (it must be on the NuGet source).
if ($Vs2019Check) { $common += '-p:Vs2019Compiler=true' }

Invoke-Tool $MSBuild (@('NexaCoder.sln', '-t:Restore') + $common)
# Rebuild: compile everything again, so -Vs2019Check really checks every file.
Invoke-Tool $MSBuild (@('NexaCoder.sln', '-t:Rebuild', '-maxCpuCount') + $common)

if (-not $SkipTests) {
    $testDll = "tests\NexaCoder.Tests\bin\$Configuration\NexaCoder.Tests.dll"
    $vstest = Find-VsFile 'Common7\IDE\Extensions\TestPlatform\vstest.console.exe'
    if ($vstest) {
        $vstestArgs = @($testDll, '/logger:console;verbosity=minimal')
        if ($TestFilter) { $vstestArgs += "/TestCaseFilter:FullyQualifiedName~$TestFilter" }
        Invoke-Tool $vstest $vstestArgs
    } elseif (Get-Command dotnet -ErrorAction SilentlyContinue) {
        $dotnetArgs = @('test', $testDll, '--nologo')
        if ($TestFilter) { $dotnetArgs += @('--filter', "FullyQualifiedName~$TestFilter") }
        Invoke-Tool 'dotnet' $dotnetArgs
    } else {
        throw "vstest.console.exe not found (Visual Studio 'Testing tools core features'). Install it, or use -SkipTests."
    }
}

# The programs: nexacoder.exe (console) and nexacoder-desktop.exe (window), their .config files (binding redirects),
# the DLLs they share, and NexaCoder's own symbols for stack traces.
New-Item -ItemType Directory -Force $Output | Out-Null
foreach ($project in @('NexaCoder.Cli', 'NexaCoder.Desktop')) {
    Get-ChildItem "src\$project\bin\$Configuration" -File | Where-Object {
        $_.Extension -in @('.exe', '.dll', '.config') -or ($_.Extension -eq '.pdb' -and $_.BaseName -match '^(nexacoder|NexaCoder\.)')
    } | Copy-Item -Destination $Output -Force
}
# WebView2Loader.dll for each processor (runtimes\win-*\native), which the desktop app's Google search loads.
$runtimes = "src\NexaCoder.Desktop\bin\$Configuration\runtimes"
if (Test-Path $runtimes) { Copy-Item $runtimes $Output -Recurse -Force }
Copy-Item nexacoder.example.json (Join-Path $Output 'nexacoder.example.json') -Force
Copy-Item nexacoder.example.yaml (Join-Path $Output 'nexacoder.example.yaml') -Force
Copy-Item nexacoder.multi-model.example.yaml (Join-Path $Output 'nexacoder.multi-model.example.yaml') -Force
Copy-Item models.example.json (Join-Path $Output 'models.example.json') -Force
Copy-Item nexacoder.policy.example.json (Join-Path $Output 'nexacoder.policy.example.json') -Force

# The evaluation tasks and their sample repositories, so 'nexacoder eval' scores a model from this folder.
foreach ($folder in @('tasks', 'repos')) {
    $source = (Resolve-Path (Join-Path 'evals' $folder)).Path
    $target = Join-Path $Output "evals\$folder"
    if (Test-Path $target) { Remove-Item $target -Recurse -Force }
    Get-ChildItem $source -Recurse -File |
        Where-Object { $_.FullName.Substring($source.Length) -notmatch '\\(bin|obj|\.vs|TestResults)\\' } |
        ForEach-Object {
            $destination = Join-Path $target $_.FullName.Substring($source.Length + 1)
            New-Item -ItemType Directory -Force (Split-Path $destination) | Out-Null
            Copy-Item $_.FullName $destination -Force
        }
}
Copy-Item evals\compare-options.ps1 (Join-Path $Output 'evals\compare-options.ps1') -Force

Write-Host ''
Write-Host "Done: $((Resolve-Path $Output).Path)\nexacoder.exe" -ForegroundColor Green
Write-Host "  Copy that folder to the target PC (Windows 10/11, nothing to install), add it to PATH,"
Write-Host "  then run 'nexacoder ping' and 'nexacoder toolcheck' in a repository."
Write-Host "  nexacoder-desktop.exe is the same agent in a window (open a folder with ctrl+o)."
Write-Host "  'nexacoder eval' scores the model on the tasks in evals\ (build and hidden tests, 0-100)."
