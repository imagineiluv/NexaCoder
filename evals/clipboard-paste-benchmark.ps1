# Reproducible synthetic content-size/estimated-token benchmark. Build Release first.
param([string]$Configuration = 'Release')
$ErrorActionPreference='Stop'
$repo = Split-Path $PSScriptRoot -Parent
[void][Reflection.Assembly]::LoadFrom((Join-Path $repo "src\NexaCoder.Core\bin\$Configuration\NexaCoder.Core.dll"))
function Median($xs){$arr=@($xs|Sort-Object);$arr[[int][Math]::Floor($arr.Count/2)]}
foreach($columns in @(3,64)){
    foreach($n in @(100,1000,10000)){
        $sb=[Text.StringBuilder]::new()
        for($i=1;$i -le $n;$i++){
            [void]$sb.Append(([string][char]9)*($columns-1))
            [void]$sb.Append("S6F11_$i")
            [void]$sb.Append([char]10)
        }
        $raw=$sb.ToString();$parse=@()
        for($i=0;$i -lt 6;$i++){
            $watch=[Diagnostics.Stopwatch]::StartNew()
            $table=[NexaCoder.Core.Text.ClipboardTable]::TryParse($raw)
            $watch.Stop()
            if($i -gt 0){$parse+=$watch.Elapsed.TotalMilliseconds}
        }
        $store=[NexaCoder.Core.Tools.ClipboardTables]::new()
        $marker=$store.Add($table)
        $paged=[Text.StringBuilder]::new()
        $first=1;$pages=0
        while($first -le $n){$page=$table.Read($first,500,10000,$true);[void]$paged.Append($page.Text);$pages++;$first=$page.LastRow+1}
        [pscustomobject]@{rows=$n;columns=$columns;rawChars=$raw.Length;markerChars=$marker.Length;allPageChars=$paged.Length;pageCount=$pages;estimatedRawTokens=[NexaCoder.Core.Agent.TokenEstimator]::Estimate($raw);estimatedMarkerTokens=[NexaCoder.Core.Agent.TokenEstimator]::Estimate($marker);estimatedFullPageTokens=[NexaCoder.Core.Agent.TokenEstimator]::Estimate($paged.ToString());parseMedianMs=[Math]::Round((Median $parse),2)} | ConvertTo-Json -Compress
    }
}
