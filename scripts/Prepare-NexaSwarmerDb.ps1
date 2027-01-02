[CmdletBinding(DefaultParameterSetName='Package')]
param(
    [Parameter(ParameterSetName='Package')][string]$PackagePath,
    [Parameter(Mandatory,ParameterSetName='Source')][string]$NexaDbCheckout,
    [Parameter(ParameterSetName='Source')][string]$OfflineFeed,
    [Parameter(ParameterSetName='Source')][string]$DotnetPath = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$version = '0.1.0-local.20261215'
$commit = 'f45b1f5523b937a4b01297747e84449a327a894c'
$expectedPackageSha = '8446A3A3CB937081738AC5602CC907DCAA14CBF4AE9219633D454A172F02C62C'
$name = "NexaDB.Aggregate.$version.nupkg"
$repository = Split-Path -Parent $PSScriptRoot
$feed = Join-Path $repository 'dist/nexadb-feed'
New-Item -ItemType Directory -Path $feed -Force | Out-Null
if ($PSCmdlet.ParameterSetName -eq 'Source') {
    $source = (Resolve-Path -LiteralPath $NexaDbCheckout).Path
    if ((git -C $source rev-parse HEAD) -ne $commit -or $LASTEXITCODE -ne 0) {
        throw "NexaDB source checkout must be pinned to $commit"
    }
    if (git -C $source status --porcelain) { throw 'NexaDB source checkout must be clean.' }
    $project = Join-Path $source 'src/NexaDB.Aggregate/NexaDB.Aggregate.csproj'
    if (!(Test-Path -LiteralPath $project)) { throw 'Aggregate project not found.' }
    Push-Location $source
    try {
    if ($OfflineFeed) {
        $local = (Resolve-Path -LiteralPath $OfflineFeed).Path
        & $DotnetPath restore $project --source $local -p:NexaDBPackAggregate=true -m:1
        if ($LASTEXITCODE -ne 0) { throw 'Pinned NexaDB offline restore failed.' }
    } else {
        & $DotnetPath restore $project -p:NexaDBPackAggregate=true -m:1
        if ($LASTEXITCODE -ne 0) { throw 'Pinned NexaDB restore failed.' }
    }
    $staging = Join-Path ([IO.Path]::GetTempPath()) ('NexaSwarmer-nexadb-pack-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $staging | Out-Null
    & $DotnetPath pack $project --no-restore -c Release -m:1 -p:NexaDBPackAggregate=true "-p:PackageVersion=$version" "-p:RepositoryCommit=$commit" -p:RepositoryBranch=refs/heads/main -o $staging
    if ($LASTEXITCODE -ne 0) { throw 'Pinned NexaDB pack failed.' }
    $PackagePath = Join-Path $staging $name
    } finally { Pop-Location }
} elseif (!$PackagePath) {
    $PackagePath = Join-Path $env:USERPROFILE ".nuget/packages/nexadb.aggregate/$version/$($name.ToLowerInvariant())"
}
$archive = (Resolve-Path -LiteralPath $PackagePath).Path
$hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
if ($PSCmdlet.ParameterSetName -eq 'Package' -and $hash -ne $expectedPackageSha) {
    throw 'Package SHA256 does not match the independently verified pinned local package. Build from the exact source checkout instead.'
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    $entry = @($zip.Entries | Where-Object FullName -match '^NexaDB.Aggregate\.nuspec$')
    if ($entry.Count -ne 1) { throw 'Invalid package manifest.' }
    $reader = [IO.StreamReader]::new($entry[0].Open())
    try { [xml]$manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
    $meta = $manifest.package.metadata
    if ($meta.id -ne 'NexaDB.Aggregate' -or $meta.version -ne $version -or
        $meta.repository.commit -ne $commit -or $meta.repository.url -ne 'https://github.com/imagineiluv/NexaDB' -or
        !$zip.GetEntry('lib/netstandard2.0/NexaDB.dll')) { throw 'Package source/version/framework mismatch.' }
} finally { $zip.Dispose() }
$dest = Join-Path $feed $name
if (Test-Path -LiteralPath $dest) {
    if ((Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash -ne $hash) {
        throw 'Local feed already has a different archive for this pinned version; use a clean checkout rather than overwriting.'
    }
} else {
    Copy-Item -LiteralPath $archive -Destination $dest
}
[pscustomobject]@{package=$name; sha256=$hash; sourceCommit=$commit; feed=$feed} | ConvertTo-Json | Set-Content -Encoding UTF8 (Join-Path $feed 'provenance.json')
Write-Output "Prepared $name in $feed (SHA256 $hash). Other NuGet dependencies still require an approved feed or package cache."


