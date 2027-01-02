param([string]$Root = (Split-Path -Parent $PSScriptRoot), [string]$NexaSplashDirectory = '')
$ErrorActionPreference='Stop'
$proj=Join-Path $Root 'src/NexaCoder.Desktop/NexaCoder.Desktop.csproj'
$json=& dotnet msbuild $proj -nologo -getItem:EmbeddedResource "-p:NexaSplashDirectory=$NexaSplashDirectory"
if($LASTEXITCODE -ne 0){throw 'MSBuild evaluation failed'}
$items=@((ConvertFrom-Json ($json -join "`n")).Items.EmbeddedResource | Where-Object LogicalName -eq 'Nexa.Startup.jpg')
if($items.Count -ne 1){throw "Expected exactly one embedded startup image, found $($items.Count)"}
if(-not (Test-Path -LiteralPath $items[0].FullPath -PathType Leaf)){throw 'Image file absent'}
if((Get-FileHash -LiteralPath $items[0].FullPath).Hash -ne '78CB23647A4570A7AC04B583BCCDA1AB37127A2F9CF6A02EA73CABAD5E7E8C6E'){throw 'Unexpected Coder image bytes'}
$cli=Join-Path $Root 'src/NexaCoder.Cli/NexaCoder.Cli.csproj'
$cliJson=& dotnet msbuild $cli -nologo -getItem:EmbeddedResource "-p:NexaSplashDirectory=$NexaSplashDirectory"
if($LASTEXITCODE -ne 0){throw 'CLI evaluation failed'}
if(@((ConvertFrom-Json ($cliJson -join "`n")).Items.EmbeddedResource | Where-Object LogicalName -eq 'Nexa.Startup.jpg').Count -ne 0){throw 'CLI must not embed a splash'}
Write-Output 'PASS Coder desktop exact resource, CLI excluded'
