# TestBench candidate canonical validation smoke (synthetic data only).
# Uses only initialize and read-only tb_validate_draft. Never saves or runs a profile.
param([Parameter(Mandatory=$true)][string]$TestBenchCli)
$ErrorActionPreference = 'Stop'
$cli=(Resolve-Path -LiteralPath $TestBenchCli).Path
if ([IO.Path]::GetFileName($cli) -ne 'NexaTestBench.Cli.exe') { throw 'Select the existing TestBench CLI executable.' }
$isolatedRoot=Join-Path ([IO.Path]::GetTempPath()) ('NexaClipboardCanonical-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($isolatedRoot) | Out-Null
$start=New-Object System.Diagnostics.ProcessStartInfo
$start.FileName=$cli
$start.Arguments=('mcp --root "'+$isolatedRoot+'"')
$start.WorkingDirectory=(Split-Path -Parent $cli)
$start.UseShellExecute=$false
$start.CreateNoWindow=$true
$start.RedirectStandardInput=$true
$start.RedirectStandardOutput=$true
$start.RedirectStandardError=$true
$start.StandardOutputEncoding=(New-Object Text.UTF8Encoding($false))
$p=[System.Diagnostics.Process]::Start($start)
$stderr=$p.StandardError.ReadToEndAsync()
function Send([object]$message) {
    $line=($message|ConvertTo-Json -Depth 20 -Compress) + "`n"
    $bytes=[Text.Encoding]::UTF8.GetBytes($line)
    $p.StandardInput.BaseStream.Write($bytes,0,$bytes.Length)
    $p.StandardInput.BaseStream.Flush()
}
function Answer {
    $task=$p.StandardOutput.ReadLineAsync()
    if(-not $task.Wait(10000) -or [string]::IsNullOrEmpty($task.Result)) {
        $diagnostic=if($p.HasExited){$stderr.Result}else{'process still running'}
        throw ('Offline MCP response missing: '+$diagnostic)
    }
    return $task.Result | ConvertFrom-Json
}
function Candidate([string]$from,[string]$to) {
    $profile=[ordered]@{
        schema='nexa-scenario/0.1'; id='fixture'; name='fixture'
        participants=@(@{id='plc';name='EQP'},@{id='client';name='HCM'},@{id='tc';name='TC'})
        modes=@(@{id='test';name='Test';target=@('client');hide=@();caution=$false})
        links=@(@{id='tc';name='TC';client='tc';server='client';kind='hsms';address='127.0.0.1:57931'})
        messages=@{
            S6F11=@{kind='secs';title='event';body= @('DATAID:U4','CEID:U4',@())}
            S6F12=@{kind='secs';title='ack';body='ACKC6:B'}
        }
        scenarios=@(@{id='T1';name='Status';steps=@(
            @{t=0;from=$from;to=$to;msg='S6F11';link='tc';items=@(@('DATAID','1'),@('CEID','9001'));text='Synthetic event';expect='Match';limit='3초'},
            @{t=1;from=$to;to=$from;msg='S6F12';link='tc';reply=$true;items=,@('ACKC6','0');text='Synthetic ack';expect='Match';limit='3초'}
        )})
    }
    return $profile|ConvertTo-Json -Depth 20 -Compress
}
try {
    Send @{jsonrpc='2.0';id=1;method='initialize';params=@{protocolVersion='2025-06-18'}}
    $init=Answer
    if ($init.id -ne 1 -or -not $init.result) { throw 'Initialize failed.' }
    Send @{jsonrpc='2.0';method='notifications/initialized'}
    Send @{jsonrpc='2.0';id=2;method='tools/list';params=@{}}
    $tools=Answer
    if ($tools.id -ne 2 -or -not ($tools.result.tools|Where-Object {$_.name -eq 'tb_validate_draft' -and $_.annotations.readOnlyHint})) { throw 'Read-only schema validator unavailable.' }
    $id=2
    foreach($pair in @(@{from='client';to='tc';label='matching'},@{from='tc';to='client';label='reversed'})) {
        $json=Candidate $pair.from $pair.to
        Send @{jsonrpc='2.0';id=(++$id);method='tools/call';params=@{name='tb_validate_draft';arguments=@{json=$json;mode='test';scenario='T1'}}}
        $response=Answer
        if($response.id -ne $id -or $response.result.isError) { throw "Validation tool returned error: $($response|ConvertTo-Json -Depth 10 -Compress)" }
        $result=$response.result.content[0].text|ConvertFrom-Json
        [PSCustomObject]@{fixture=$pair.label;valid=$result.valid;workflowValid=$result.workflowValid;revision=$result.profileRevision;saved=$result.saved;executed=$result.executed}
        if(-not $result.valid -or -not $result.workflowValid -or $result.saved -ne $false -or $result.executed -ne $false) {
            throw "Fixture not structurally valid: $($result|ConvertTo-Json -Depth 10 -Compress)"
        }
    }
    # Passing both structural checks demonstrates why source-fidelity checks are necessary.
    # Native ClipboardScenarioTests compare source arrows and reject the reversed candidate.
}
finally {
    $p.StandardInput.Close()
    if (-not $p.WaitForExit(3000)) { $p.Kill();$p.WaitForExit() }
    $p.Dispose()
}
