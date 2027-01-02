# Isolated Windows synthetic integration: no real model or production repository.
param([Parameter(Mandatory=$true)][string]$BinaryDirectory)
$ErrorActionPreference='Stop'
$bin=(Resolve-Path $BinaryDirectory).Path
$root=Join-Path $env:TEMP ("swarm-v4-proposal-api-"+[Guid]::NewGuid().ToString('N'))
$repo=Join-Path $root 'fixture';New-Item -ItemType Directory $repo -Force|Out-Null
$git=(Get-Command git).Source;$dotnet=(Get-Command dotnet).Source
& $git -C $repo init -q
'// protected synthetic test'|Set-Content -Encoding ASCII "$repo\Check.cs"
'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>'|Set-Content -Encoding ASCII "$repo\Fixture.csproj"
& $git -C $repo add Check.cs Fixture.csproj
& $git -C $repo -c user.name=synthetic -c user.email=synthetic@localhost commit -q -m fixture
if($LASTEXITCODE){throw 'Synthetic Git init failed'}
function Port(){ $l=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0);$l.Start();$n=$l.LocalEndpoint.Port;$l.Stop();return $n }
$modelPort=Port;$serverPort=Port;while($serverPort -eq $modelPort){$serverPort=Port}
$env:NEXASWARMER_DATA_DIR=$root;$env:SWARM_V4_SYNTHETIC_TOKEN='v4-synthetic-not-real'
$profile=@{id='alpha';repository=$repo;gitExecutable=$git;modelEndpoint="http://127.0.0.1:$modelPort/v1";model='glm-5.2';apiKeyEnvironment='SWARM_V4_SYNTHETIC_TOKEN';
    testExecutable=$dotnet;testArguments=@('test','Fixture.csproj','--logger','trx;LogFileName={trx}');protectedTestPaths=@('Check.cs');allowTrustedExecution=$true;enableQaPlan=$true}
@{port=$serverPort;projects=@($profile)}|ConvertTo-Json -Depth 15|Set-Content -Encoding ASCII "$root\server.json"
@'
param([int]$Port,[string]$Audit)
$ErrorActionPreference='Stop'
$l=[Net.HttpListener]::new();$l.Prefixes.Add("http://127.0.0.1:$Port/");$l.Start()
try{
while($l.IsListening){
 $c=$l.GetContext()
 try {
  $rd=[IO.StreamReader]::new($c.Request.InputStream);$req=$rd.ReadToEnd()|ConvertFrom-Json;$rd.Dispose()
  if($c.Request.Url.AbsolutePath -ne '/v1/chat/completions' -or $req.model -ne 'glm-5.2' -or $c.Request.Headers['Authorization'] -ne 'Bearer v4-synthetic-not-real' -or @($req.tools|Where-Object {$_ -ne $null}).Count -ne 0){throw 'Unexpected routing or tools'}
  $user=@($req.messages|Where-Object role -eq 'user')[-1].content|ConvertFrom-Json
  if((($user.PSObject.Properties.Name|Sort-Object) -join ',') -ne 'allowedProjectIds,goal,name,verifiedSameRepositoryGroups' -or ($user.allowedProjectIds -join ',') -ne 'alpha'){throw 'Unexpected data surface'}
  Add-Content $Audit ('SAFE '+$user.goal)
  $content='{"nodes":[{"id":"a","projectId":"alpha","goal":"Implement isolated behavior","dependencies":[]},{"id":"b","projectId":"alpha","goal":"Check integration","dependencies":[{"nodeId":"a","kind":"requiresIntegratedCandidate"}]}]}'
  $finish='stop'
  switch($user.goal){
   'slowReady' {Start-Sleep -Milliseconds 1700}
   'bad' {$content='{"nodes":[],"secret":"PRIVATE_RAW_DIAGNOSTIC"}'}
   'badFinish' {$finish='length'}
   'tool' {$finish='tool_calls'}
   'slowCancel' {Start-Sleep -Seconds 3}
   'timeout' {Start-Sleep -Seconds 8}
   'changedDuring' {Start-Sleep -Seconds 2}
   'huge' {$content='x'*1100000}
  }
  $obj=@{id='synthetic';object='chat.completion';model='glm-5.2';choices=@(@{index=0;message=@{role='assistant';content=$content};finish_reason=$finish});usage=@{prompt_tokens=100;completion_tokens=50;total_tokens=150}}
  if($user.goal -eq 'tool'){$obj.choices[0].message.tool_calls=@(@{id='tool1';type='function';function=@{name='write';arguments='{}'}})}
  $bytes=[Text.Encoding]::UTF8.GetBytes(($obj|ConvertTo-Json -Depth 12 -Compress));$c.Response.ContentType='application/json';$c.Response.ContentLength64=$bytes.Length;$c.Response.OutputStream.Write($bytes,0,$bytes.Length);$c.Response.Close()
 }catch{
  if($_.Exception -isnot [System.Net.HttpListenerException] -and $_.Exception -isnot [ObjectDisposedException]){Add-Content $Audit ('ERROR '+$_.Exception.GetType().Name)}
  try{$c.Response.StatusCode=500;$c.Response.Close()}catch{}
 }
}
}finally{$l.Close()}
'@ | Set-Content -Encoding UTF8 "$root\fake.ps1"
$proc=Start-Process (Get-Process -Id $PID).Path -ArgumentList @('-NoProfile','-File',('"'+$root+'\fake.ps1"'),$modelPort,('"'+$root+'\audit.log"')) -WindowStyle Hidden -PassThru
$server=Start-Process "$bin\NexaSwarmer.Server.exe" -WindowStyle Hidden -PassThru -RedirectStandardOutput "$root\server.out" -RedirectStandardError "$root\server.err"
try{
 Start-Sleep -Seconds 2
 if($proc.HasExited -or $server.HasExited){throw 'Synthetic service startup failed'}
 $headers=@{Authorization='Bearer '+(Get-Content "$root\local.token" -Raw).Trim()};$base="http://127.0.0.1:$serverPort/api/v1/"
 function Call($route,$method='GET',$body=$null){$arg=@{Uri=$base+$route;Headers=$headers;Method=$method;TimeoutSec=10;UseBasicParsing=$true};if($body -ne $null){$arg.ContentType='application/json';$arg.Body=$body|ConvertTo-Json -Depth 20 -Compress};Invoke-RestMethod @arg}
 function Assert($ok,$name){if(!$ok){throw "Assertion $name failed"};Add-Content "$root\assertions.log" ("PASS "+$name)}
 function Begin($goal,$timeout=60){$config=Call config;Call 'workflows/proposals' POST @{name='synthetic draft';goal=$goal;plannerProjectId='alpha';allowedProjectIds=@('alpha');expectedConfigRevision=$config.revision;timeoutSeconds=$timeout}}
 function Get($id){Call "workflows/proposals/$id"}
 function Wait($id){$sw=[Diagnostics.Stopwatch]::StartNew();do{$p=Get $id;if($sw.Elapsed.TotalSeconds -gt 25){throw 'Proposal did not reach terminal state'};if($p.state -in @('queued','running')){Start-Sleep -Milliseconds 150}}while($p.state -in @('queued','running'));return $p}
 function FailCode($route,$method,$body,$status){try{Call $route $method $body|Out-Null;return $false}catch{return [int]$_.Exception.Response.StatusCode -eq $status}}
 $p=Begin slowReady;Assert ($p.state -in @('queued','running')) 'Asynchronous immediate admission';Assert (@(Call projects).Count -eq 1) 'Polling API remains responsive'
 $p=Wait $p.id;Assert ($p.state -eq 'ready' -and $p.draft.nodes.Count -eq 2 -and $p.draft.nodes[1].dependencies[0].kind -eq 'requiresIntegratedCandidate') 'Validated same-repo draft'
 Assert ((Call templates).Count -eq 0 -and (Call jobs).Count -eq 0) 'Proposal causes no writes or jobs'
 $config=Call config;$config.config.projects[0]|Add-Member NoteProperty teamName 'changed' -Force;Call config PUT $config|Out-Null
 Assert (FailCode templates POST $p.draft 409) 'Stale proposal save refused'
 $p=Begin valid;$p=Wait $p.id;Assert ($p.state -eq 'ready') 'Ready with new config'
 $saved=Call templates POST $p.draft;Assert ($saved.nodes.Count -eq 2 -and (Call jobs).Count -eq 0) 'Only explicit save creates template'
 $p=Begin changedDuring;$id=$p.id;$config=Call config;$config.config.projects[0].teamName='changed-again';Call config PUT $config|Out-Null
 $p=Wait $id;Assert ($p.state -eq 'failed' -and $p.errorCode -eq 'profileChanged' -and $p.draft -eq $null) 'Config changed during generation refuses draft'
 $p=Wait ((Begin tool).id);Assert ($p.state -eq 'failed' -and $p.draft -eq $null) 'Unrequested tool response refused'
 $p=Wait ((Begin bad).id);Assert ($p.state -eq 'failed' -and $p.errorCode -eq 'invalidResponse' -and $p.draft -eq $null -and !($p|ConvertTo-Json -Depth 10).Contains('PRIVATE_RAW_DIAGNOSTIC')) 'Malformed response refused without leak'
 $p=Wait ((Begin badFinish).id);Assert ($p.state -eq 'failed' -and $p.draft -eq $null) 'Truncated finish refused'
 $p=Begin slowCancel;$id=$p.id;$p=Call "workflows/proposals/$id/cancel" POST @{};Assert ($p.state -eq 'cancelled' -and $p.draft -eq $null) 'Cancel seals proposal'
 Start-Sleep -Seconds 4;$p=Get $id;Assert ($p.state -eq 'cancelled' -and $p.draft -eq $null) 'Late cancelled result not published'
 $p=Wait ((Begin huge).id);Assert ($p.state -eq 'failed' -and $p.draft -eq $null) 'Raw response cap refuses oversized data'
 $p=Wait ((Begin timeout 5).id);Assert ($p.state -eq 'failed' -and $p.errorCode -eq 'timeout') 'Transport timeout sealed'
 Start-Sleep -Seconds 4;Assert ((Call templates).Count -eq 1 -and (Call jobs).Count -eq 0) 'No implicit execution'
 Assert ((Get-Content "$root\audit.log"|Where-Object {$_ -like 'SAFE *'}).Count -ge 6) 'Requests honored configured route and no-tools scope'
 Get-Content "$root\assertions.log";"Artifacts: $root"
}finally{if(!$server.HasExited){Stop-Process -Id $server.Id};if(!$proc.HasExited){Stop-Process -Id $proc.Id}}
