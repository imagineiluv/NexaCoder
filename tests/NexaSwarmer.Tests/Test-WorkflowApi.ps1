param([Parameter(Mandatory=$true)][string]$ServerDirectory)
$ErrorActionPreference='Stop'
$server=Join-Path (Resolve-Path -LiteralPath $ServerDirectory).Path 'NexaSwarmer.Server.exe'
if(!(Test-Path -LiteralPath $server)){ throw 'Build the Server Release first.' }
$root=Join-Path ([IO.Path]::GetTempPath()) ('swarm-workflow-api-'+[guid]::NewGuid().ToString('N'))
$bin=Join-Path $root 'bin'; $data=Join-Path $root 'data'; $repo=Join-Path $root 'repo'
New-Item -ItemType Directory -Path $bin,$data,$repo | Out-Null
# Synthetic HTTP fixture: deliberately omit Worker so no model or user source is ever touched.
Get-ChildItem -LiteralPath $ServerDirectory -File | Where-Object Name -ne 'NexaSwarmer.Worker.exe' | Copy-Item -Destination $bin
$git=(Get-Command git.exe).Source; $dotnet=(Get-Command dotnet.exe).Source
& $git -C $repo init -q
if($LASTEXITCODE -ne 0){throw 'git init failed'}
'protected fixture' | Set-Content -LiteralPath (Join-Path $repo 'Check.cs')
& $git -C $repo add Check.cs
& $git -C $repo -c user.name=Fixture -c user.email=fixture@localhost -c core.hooksPath=NUL -c commit.gpgsign=false commit -qm baseline
if($LASTEXITCODE -ne 0){throw 'git fixture failed'}
# Reserve a loopback port, release then start, retry only the fixture process if needed.
$listener=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0);$listener.Start()
$port=([Net.IPEndPoint]$listener.LocalEndpoint).Port;$listener.Stop()
$config=@{port=$port;maxParallelJobs=1;projects=@(@{id='fixture';repository=$repo;gitExecutable=$git;modelEndpoint='http://127.0.0.1:1/v1';model='fixture';testExecutable=$dotnet;testArguments=@('test','Demo.csproj','--logger','trx;LogFileName={trx}');protectedTestPaths=@('Check.cs');allowTrustedExecution=$true;stageTimeoutSeconds=5})}
$config | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $data 'server.json') -Encoding utf8
$prev=$env:NEXASWARMER_DATA_DIR; $env:NEXASWARMER_DATA_DIR=$data
$serverProcess=$null
$client=[Net.Http.HttpClient]::new([Net.Http.HttpClientHandler]@{UseProxy=$false;AllowAutoRedirect=$false});$client.Timeout=[TimeSpan]::FromSeconds(5)
$base="http://127.0.0.1:$port/api/v1/"
$token=$null; $script:checks=0
function Request([string]$Path,[string]$Method='GET',$Body=$null,[int]$Status=200,[bool]$Auth=$true,[bool]$Raw=$false,[bool]$Origin=$false){
    $request=[Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($Method),($base+$Path))
    try {
        if($Auth){$request.Headers.Authorization=[Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer',$token)}
        if($Origin){$request.Headers.Add('Origin','http://example.invalid')}
        if($null -ne $Body){
            $payload=if($Raw){[string]$Body}else{$Body|ConvertTo-Json -Depth 20 -Compress}
            $request.Content=[Net.Http.StringContent]::new($payload,[Text.Encoding]::UTF8,'application/json')
        }
        $response=$client.SendAsync($request).GetAwaiter().GetResult()
        try{
            $text=$response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            if([int]$response.StatusCode -ne $Status){throw "$Method $Path expected $Status got $([int]$response.StatusCode): $text"}
            $script:checks++
            if($text){return $text|ConvertFrom-Json}
        } finally {$response.Dispose()}
    } finally {$request.Dispose()}
}
function Start-Fixture {
    $script:serverProcess=Start-Process -FilePath (Join-Path $bin 'NexaSwarmer.Server.exe') -WorkingDirectory $bin -WindowStyle Hidden -PassThru
    for($i=0;$i -lt 80;$i++){
        if($serverProcess.HasExited){throw "Fixture server exited: $($serverProcess.ExitCode)"}
        $keyPath=Join-Path $data 'local.token'
        if(Test-Path -LiteralPath $keyPath){
            $script:token=(Get-Content -LiteralPath $keyPath -Raw).Trim()
            try{ $null=Request health; return }catch{}
        }
        Start-Sleep -Milliseconds 250
    }
    throw 'Fixture server did not start'
}
function Stop-Fixture {
    if($serverProcess -and !$serverProcess.HasExited){Stop-Process -Id $serverProcess.Id; $serverProcess.WaitForExit()}
}
function Assert($Condition,[string]$Message){
    if(!$Condition){throw $Message};$script:checks++
}
function Node([string]$Id,[string[]]$Deps=@()){
    @{id=$Id;projectId='fixture';goal='Synthetic task '+$Id;profileRevision='untrusted';dependencies=@($Deps|ForEach-Object{@{nodeId=$_;kind='orderOnly'}})}
}
try{
    Start-Fixture
    $null=Request templates GET $null 401 $false
    $null=Request templates GET $null 403 $true $false $true
    $null=Request templates POST '{"name":"x","name":"y","nodes":[]}' 400 $true $true
    $null=Request templates POST '{"name":"x","nodes":[{"id":"a","ID":"b"}]}' 400 $true $true
    $null=Request templates POST @{name='cycle';nodes=@((Node a b),(Node b a))} 400
    $null=Request templates POST @{name=('X'*65536);nodes=@((Node a))} 400
    $null=Request templates POST @{name='x';unknown='x';nodes=@((Node a))} 400
    $t=Request templates POST @{name='Demo';provenance='synthetic';nodes=@((Node a),(Node b a))} 201
    Assert ($t.revision -eq 1 -and $t.nodes[0].profileRevision -ne 'untrusted') 'Coordinator must pin profile revision'
    $null=Request templates POST @{templateId=$t.id;expectedRevision=99;name='Stale';nodes=@((Node a))} 409
    $t2=Request templates POST @{templateId=$t.id;expectedRevision=1;name='Edited';nodes=@((Node a))} 201
    Assert ($t2.revision -eq 2 -and $t2.id -eq $t.id) 'Immutable revision update'
    $templates=@(Request templates); Assert ($templates.Count -eq 1 -and $templates[0].revision -eq 2) 'Latest template listing'
    $null=Request templates/run POST @{templateId='bad';revision=1;requestId=[guid]::NewGuid().ToString('N');confirmed=$true} 400
    $null=Request templates/run POST @{templateId=$t.id;revision=1;requestId=[guid]::NewGuid().ToString('N');confirmed=$false} 400
    $future=Request schedules POST @{templateId=$t.id;revision=2;startUtc=[datetimeoffset]::UtcNow.AddMinutes(30).ToString('o');intervalMinutes=5;maxOccurrences=2;graceMinutes=5;confirmed=$false} 201
    $future=Request "schedules/$($future.id)/enabled" POST @{expectedVersion=1;enabled=$true;confirmed=$true}
    $future=Request "schedules/$($future.id)/enabled" POST @{expectedVersion=2;enabled=$false;confirmed=$true}
    Assert (!$future.enabled -and $future.version -eq 3 -and $future.nextSequence -eq 0) 'Pause future schedule without creating jobs'
    $s=Request schedules POST @{templateId=$t.id;revision=2;startUtc=[datetimeoffset]::UtcNow.AddMinutes(-2).ToString('o');intervalMinutes=5;maxOccurrences=1;graceMinutes=0;confirmed=$false} 201
    Assert (!$s.enabled -and $s.version -eq 1) 'Explicit disabled schedule'
    $null=Request "schedules/$($s.id)/enabled" POST @{expectedVersion=1;confirmed=$true} 400
    $null=Request "schedules/$($s.id)/enabled" POST @{expectedVersion=99;enabled=$false;confirmed=$true} 409
    $null=Request "schedules/$($s.id)/enabled" POST @{expectedVersion=1;enabled=$true;confirmed=$false} 409
    $s=Request "schedules/$($s.id)/enabled" POST @{expectedVersion=1;enabled=$true;confirmed=$true}
    Assert ($s.enabled -and $s.version -eq 2) 'Explicit activation accepted'
    # Expired occurrence must be recorded, skipped, exhausted and not replayed.
    $occ=$null
    for($i=0;$i -lt 40;$i++){
        $o=@(Request occurrences)|Where-Object scheduleId -eq $s.id
        if($o){$occ=$o|Select-Object -First 1;break};Start-Sleep -Milliseconds 250
    }
    Assert ($null -ne $occ -and $occ.id -eq ('s'+$s.id+'-0') -and @($occ.nodeJobs.PSObject.Properties).Count -eq 0) 'Expired schedule materialized without jobs'
    $read=Request "occurrences/$($occ.id)"
    Assert ($read.id -eq $occ.id) 'Occurrence detail exact'
    $null=Request occurrences/not-an-id GET $null 400
    $null=Request ('occurrences/m'+[guid]::NewGuid().ToString('N')) GET $null 404
    $schedule=@(Request schedules)|Where-Object id -eq $s.id
    Assert (!$schedule.enabled -and $schedule.nextSequence -eq 1) 'Finite occurrence exhausted'
    Stop-Fixture; Start-Fixture
    Assert (@(Request occurrences).Count -eq 1) 'No schedule replay after restart'
    $runId=[guid]::NewGuid().ToString('N')
    $manual=@{templateId=$t.id;revision=1;requestId=$runId;confirmed=$true}
    $m=Request templates/run POST $manual 201
    $replay=Request templates/run POST $manual 201
    Assert ($replay.id -eq $m.id -and $m.id -eq ('m'+$runId)) 'Manual run idempotent'
    $null=Request templates/run POST @{templateId=$t.id;revision=2;requestId=$runId;confirmed=$true} 409
    Stop-Fixture;Start-Fixture
    $replay=Request templates/run POST $manual 201
    Assert ($replay.id -eq $m.id -and @(Request occurrences).Count -eq 2) 'Manual replay durable and no duplicate occurrence'
    Write-Output "PASS $script:checks HTTP/fixture assertions; fixture $root"
} finally {
    Stop-Fixture
    $client.Dispose()
    $env:NEXASWARMER_DATA_DIR=$prev
    # Keep isolated fixture for evidence; do not delete data or processes belonging to any other run.
}
