param(
    [Parameter(Mandatory=$true)][string]$CoderExe,
    [Parameter(Mandatory=$true)][string]$SvnExe,
    [Parameter(Mandatory=$true)][string]$SvnAdminExe
)
$ErrorActionPreference = 'Stop'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('nexa-svn-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot | Out-Null
$repo = Join-Path $testRoot 'repo'
$wc = Join-Path $testRoot 'working copy'
$cfg = Join-Path $testRoot 'config'
New-Item -ItemType Directory -Path $cfg | Out-Null
function Svn { & $SvnExe --non-interactive --config-dir $cfg @args | Out-Null; if ($LASTEXITCODE) { throw "svn failed: $args" } }
& $SvnAdminExe create $repo
if ($LASTEXITCODE) { throw 'svnadmin create failed' }
$url = ([uri]$repo).AbsoluteUri
Svn checkout $url $wc
$file = Join-Path $wc 'code.txt'
$secret = Join-Path $wc '.env'
[IO.File]::WriteAllText($file, "baseline 한글`n", $utf8)
[IO.File]::WriteAllText($secret, "SYNTHETIC_PRIVATE_ORIGINAL`n", $utf8)
Svn add $file $secret
Svn commit $wc -m 'initial fixture'
Svn update $wc
[IO.File]::AppendAllText($file, "local edit`n", $utf8)
[IO.File]::AppendAllText($secret, "SYNTHETIC_PRIVATE_EDIT`n", $utf8)
function State {
    [xml]$xml = (& $SvnExe --non-interactive --config-dir $cfg status --xml $wc | Out-String)
    if ($LASTEXITCODE) { throw 'SVN status failed' }
    # SVN does not guarantee XML attribute order; compare semantic entries.
    $rows = foreach ($entry in $xml.status.target.entry) {
        $st = $entry.'wc-status'
        "$($entry.path)|$($st.item)|$($st.props)|$($st.revision)|$($st.commit.revision)"
    }
    ($rows | Sort-Object) -join "`n"
}
$before = State
$hashBefore = (Get-FileHash $file).Hash
$secretHashBefore = (Get-FileHash $secret).Hash
$script:id = 0
$script:passed = 0
function Check($ok, $label) { if (!$ok) { throw "FAIL $label" }; $script:passed++; Write-Output "PASS $label" }
function Start-Mcp([bool]$remote, [string]$workingRoot=$wc) {
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = $CoderExe
    $psi.Arguments = 'svn-mcp --root "' + $workingRoot + '" --svn-exe "' + $SvnExe + '" --config-dir "' + $cfg + '"'
    if ($remote) { $psi.Arguments += ' --allow-remote' }
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = $utf8
    $psi.StandardErrorEncoding = $utf8
    $script:p = [Diagnostics.Process]::Start($psi)
    $script:err = $p.StandardError.ReadToEndAsync()
}
function Request($method, $parameters) {
    $script:id++
    $line = @{jsonrpc='2.0';id=$id;method=$method;params=$parameters} | ConvertTo-Json -Compress -Depth 12
    $p.StandardInput.WriteLine($line)
    $p.StandardInput.Flush()
    $read = $p.StandardOutput.ReadLineAsync()
    if (!$read.Wait(40000)) { throw "timeout $method" }
    if (!$read.Result) { throw "empty $method" }
    $r = $read.Result | ConvertFrom-Json
    if ($r.id -ne $id -or $r.error) { throw "RPC failed: $($read.Result)" }
    $r.result
}
function Call($name, $a=@{}) { Request 'tools/call' @{name=$name;arguments=$a} }
function Body($r) { ($r.content | ForEach-Object text) -join "`n" }
function Init {
    $r = Request 'initialize' @{protocolVersion='2025-03-26';capabilities=@{};clientInfo=@{name='fixture';version='1'}}
    Check ($r.serverInfo.name -eq 'nexa-svn-mcp') 'initialize'
    $p.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
    $p.StandardInput.Flush()
}
function Stop-Mcp {
    if ($script:p) { $p.StandardInput.Close(); if (!$p.WaitForExit(5000)) {$p.Kill()}; $p.Dispose(); $script:p=$null }
}
try {
    Start-Mcp $false
    Init
    $list = Request 'tools/list' @{}
    Check ($list.tools.Count -eq 6 -and @($list.tools | Where-Object {!$_.annotations.readOnlyHint}).Count -eq 0) 'six read-only tools'
    $s = Call 'svn_status'
    Check (!$s.isError -and (Body $s) -match 'code.txt' -and (Body $s) -notmatch '\.env|SYNTHETIC_PRIVATE') 'status redacts sensitive paths'
    $d = Call 'svn_diff' @{path='code.txt'}
    Check (!$d.isError -and (Body $d).Contains('+local edit') -and !(Body $d).Contains('SYNTHETIC_PRIVATE')) ('specific file diff' + $(if($d.isError){': '+(Body $d)}))
    $r = Call 'svn_cat' @{path='code.txt'}
    Check (!$r.isError -and (Body $r).Contains('baseline') -and !(Body $r).Contains('local edit')) 'cat BASE'
    $r = Call 'svn_info'
    Check (!$r.isError -and (Body $r) -match 'revision') 'local info'
    foreach ($a in @(@{},@{path='.'},@{path='.env'},@{path='../outside'},@{path='C:/outside'},@{path='code.txt:secret'},@{path='code.txt@HEAD'},@{path='code.txt';revision='HEAD'})) {
        $r = Call 'svn_diff' $a
        Check ($r.isError -and !(Body $r).Contains('SYNTHETIC_PRIVATE')) ('blocked unsafe diff ' + ($a | ConvertTo-Json -Compress))
    }
    $r=Call 'svn_cat' @{path='.env'}
    Check ($r.isError) 'secret cat blocked'
    $r=Call 'svn_log'
    Check ($r.isError) 'remote log disabled by default'
    $r=Call 'svn_cat' @{path='code.txt';revision='HEAD'}
    Check ($r.isError) 'remote cat disabled by default'
    $r=Call 'svn_commit'
    Check ($r.isError) 'unknown write tool blocked'
    Stop-Mcp
    Start-Mcp $true
    Init
    $r=Call 'svn_log'
    Check (!$r.isError -and (Body $r).Contains('initial fixture')) 'log with opt-in'
    $r=Call 'svn_blame' @{path='code.txt'}
    Check (!$r.isError -and (Body $r).Contains('baseline')) 'blame with opt-in'
    $r=Call 'svn_cat' @{path='code.txt';revision='HEAD'}
    Check (!$r.isError -and (Body $r).Contains('baseline')) 'cat HEAD with opt-in'
    Stop-Mcp
    $version = & $SvnExe --version --quiet
    if ([version]$version -ge [version]'1.15') {
        $pod = Join-Path $testRoot 'on-demand'
        Svn checkout --store-pristine=no $url $pod
        [IO.File]::AppendAllText((Join-Path $pod 'code.txt'), "pristine on demand edit`n", $utf8)
        Start-Mcp $false $pod
        Init
        $r=Call 'svn_diff' @{path='code.txt'}
        Check ($r.isError -and (Body $r) -match 'Pristines On Demand') 'on-demand local diff blocked'
        $r=Call 'svn_cat' @{path='code.txt'}
        Check ($r.isError -and (Body $r) -match 'Pristines On Demand') 'on-demand BASE cat blocked'
        Stop-Mcp
    }
    Check ((State) -eq $before) 'working copy status unchanged'
    Check ((Get-FileHash $file).Hash -eq $hashBefore -and (Get-FileHash $secret).Hash -eq $secretHashBefore) 'working file hashes unchanged'
    # Diagnostic uses the same default registry as interactive CLI/WPF. The only
    # setting is the approved nonstandard svn.exe path, not an mcpServers entry.
    $builtinConfig = Join-Path $testRoot 'builtin.json'
    [IO.File]::WriteAllText($builtinConfig, (@{svn=@{executable=$SvnExe};simulators=@{enabled=$false}} | ConvertTo-Json -Depth 4), $utf8)
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = $CoderExe
    $psi.Arguments = 'mcp --root "' + $wc + '" --config "' + $builtinConfig + '"'
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.EnvironmentVariables['NEXACODER_USER_DIR'] = $cfg
    $psi.EnvironmentVariables['APPDATA'] = $cfg
    $diag = [Diagnostics.Process]::Start($psi)
    try {
        $stdout = $diag.StandardOutput.ReadToEndAsync()
        $stderr = $diag.StandardError.ReadToEndAsync()
        if (!$diag.WaitForExit(60000)) { $diag.Kill(); throw 'Built-in MCP diagnostic timeout' }
        $body = $stdout.Result + $stderr.Result
        Check ($diag.ExitCode -eq 0 -and $body -match 'svn: connected' -and $body -match 'svn_svn_status' -and $body -match 'svn_svn_diff' -and $body -match 'svn_svn_info' -and $body -match 'svn_svn_cat' -and $body -notmatch 'svn_svn_log|svn_svn_blame') 'built-in registry connects without mcpServers and offers four offline tools'
    } finally { $diag.Dispose() }
    Write-Output "PASS TOTAL $passed"
} finally {
    Stop-Mcp
    Write-Output "Fixture: $testRoot"
}
