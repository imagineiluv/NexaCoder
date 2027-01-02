[CmdletBinding()]
param(
    [string]$Destination = (Join-Path ([System.IO.Path]::GetTempPath()) ("NexaSwarmer-demo-" + [Guid]::NewGuid().ToString("N").Substring(0, 8)))
)
$ErrorActionPreference = 'Stop'
$destinationPath = [System.IO.Path]::GetFullPath($Destination)
if (Test-Path -LiteralPath $destinationPath) { throw "Choose a new destination that does not exist: $destinationPath" }
foreach ($name in @('GIT_DIR','GIT_WORK_TREE','GIT_INDEX_FILE','GIT_COMMON_DIR','GIT_OBJECT_DIRECTORY','GIT_ALTERNATE_OBJECT_DIRECTORIES')) {
    if ([Environment]::GetEnvironmentVariable($name)) { throw "Unexpected Git environment variable $name. Open a normal shell first." }
}
$git = (Get-Command git -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
New-Item -ItemType Directory -Path $destinationPath | Out-Null
$utf8 = [Text.UTF8Encoding]::new($false)
function SaveFile([string]$name, [string]$content) {
    [IO.File]::WriteAllText((Join-Path $destinationPath $name), $content + [Environment]::NewLine, $utf8)
}
SaveFile 'Calc.cs' 'public static class Calc { public static int Value => 1; }'
SaveFile 'Check.cs' (@(
    'using Xunit;',
    'public sealed class Check',
    '{',
    '    [Fact] public void ValueIsTwo() => Assert.Equal(2, Calc.Value);',
    '    [Fact] public void ValueIsPositive() => Assert.True(Calc.Value > 0);',
    '}'
) -join [Environment]::NewLine)
SaveFile 'Demo.Tests.csproj' (@(
    '<Project Sdk="Microsoft.NET.Sdk">',
    '  <PropertyGroup><TargetFramework>net8.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>',
    '  <ItemGroup>',
    '    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.11.1" />',
    '    <PackageReference Include="xunit" Version="2.4.2" />',
    '    <PackageReference Include="xunit.runner.visualstudio" Version="2.4.5" />',
    '  </ItemGroup>',
    '</Project>'
) -join [Environment]::NewLine)
SaveFile '.gitignore' (@('bin/','obj/','TestResults/','.nexacoder/') -join [Environment]::NewLine)
function InvokeDemoGit([string[]]$argv) {
    & $git -C $destinationPath @argv
    if ($LASTEXITCODE -ne 0) { throw "Git command failed. The new demo directory is retained for inspection." }
}
InvokeDemoGit @('init','--template=','-q')
$hooks = Join-Path $destinationPath '.git\nexa-empty-hooks'
New-Item -ItemType Directory -Path $hooks | Out-Null
InvokeDemoGit @('-c',"core.hooksPath=$hooks",'add','--','Calc.cs','Check.cs','Demo.Tests.csproj','.gitignore')
InvokeDemoGit @('-c',"core.hooksPath=$hooks",'-c','commit.gpgsign=false','-c','user.name=NexaSwarmer Demo','-c','user.email=demo@localhost','commit','-qm','Initial demo with one intentionally failing test')
Write-Host ""
Write-Host "NexaSwarmer disposable demo created. No model or server settings were changed."
Write-Host "Project ID: demo"
Write-Host "Repository: $destinationPath"
Write-Host "Git executable: $git"
Write-Host "Test executable: $dotnet"
Write-Host "Protected test path: Check.cs"
Write-Host "Test arguments (one per line):"
Write-Host "test"
Write-Host "Demo.Tests.csproj"
Write-Host "--logger"
Write-Host 'trx;LogFileName={trx}'
Write-Host "Goal: Change the implementation so Calc.Value returns 2. Do not alter tests."
Write-Host "Expected initial test result: one failure and one pass. The agent should fix only Calc.cs."
