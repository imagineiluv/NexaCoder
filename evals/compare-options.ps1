<#
.SYNOPSIS
Runs 'nexacoder eval' without the optional features and then with one of them at a time, and compares the reports.

.DESCRIPTION
Uses the server and model of your settings (nexacoder.json next to nexacoder.exe, or ~/.nexacoder/config.json), or -Model and -BaseUrl.
Your settings files are not changed: what differs is given to each run with --config. Every option is one more full run, so start
with a few: -Options router,pipeline. -List shows what would run.

.EXAMPLE
powershell -ExecutionPolicy Bypass -File evals\compare-options.ps1 -Options router,pipeline -Repeat 3 -Jobs 4
#>
param(
    # router, subagents, architect, similarExample, pipeline, attempts, withoutSkills; separated by commas
    [string[]]$Options = @('router', 'subagents', 'architect', 'similarExample', 'pipeline', 'attempts'),
    [string]$Filter,
    [int]$Repeat = 3,
    [int]$Jobs = 1,
    [string]$Model,
    [string]$BaseUrl,
    # Which model designs the change: the main one (same) or the one of llm.escalation (escalation)
    [ValidateSet('same', 'escalation')][string]$Architect = 'same',
    [int]$Attempts = 3,
    [int]$GoalRounds = 3,
    # A report of an earlier run without options, instead of a new one
    [string]$Baseline,
    [string]$Program,
    [switch]$List
)

$ErrorActionPreference = 'Stop'
# nexacoder writes UTF-8; read as anything else, messages that are not in English are garbled here and in a redirected log.
try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false } catch { } # no console, as in the ISE

$all = [ordered]@{
    router         = @{ Set = @{ router = @{ enabled = $true } } }
    subagents      = @{ Set = @{ subagent = @{ enabled = $true } } }
    architect      = @{ Set = @{ architect = $Architect } }
    similarExample = @{ Examples = $true }
    pipeline       = @{ Set = @{ pipeline = 'bugfix' } }
    attempts       = @{ Goal = $true; Args = @('--attempts', "$Attempts") }
    withoutSkills  = @{ Set = @{ skills = 'off' } }
}

# With -File, "a,b" arrives as one string.
$chosen = @($Options | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
foreach ($name in $chosen) {
    if (-not $all.Contains($name)) { throw "-Options: there is no option '$name' ($($all.Keys -join ', '))." }
}
$chosen = @($all.Keys | Where-Object { $chosen -contains $_ })

if (-not $Program) {
    $places = @((Join-Path $PSScriptRoot '..\nexacoder.exe'), (Join-Path $PSScriptRoot '..\dist\nexacoder.exe'))
    $Program = $places | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $Program) { throw 'nexacoder.exe not found. Run build.ps1 first, or name it with -Program.' }
}
$Program = (Resolve-Path $Program).Path
$tasks = Join-Path $PSScriptRoot 'tasks'
if ($Baseline) { $Baseline = (Resolve-Path $Baseline).Path }

$common = @('eval', $tasks, '--repeat', "$Repeat", '--jobs', "$Jobs")
if ($Filter) { $common += @('--filter', $Filter) }
if ($Model) { $common += @('--model', $Model) }
if ($BaseUrl) { $common += @('--base-url', $BaseUrl) }
$asGoal = @('--goal-rounds', "$GoalRounds")

$work = Join-Path ([IO.Path]::GetTempPath()) ('nexacoder-compare-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force $work | Out-Null

# Every optional feature off, whatever the settings say, and then what this run turns on.
function New-Settings([string]$name, $set) {
    $agent = @{
        router = @{ enabled = $false }; subagent = @{ enabled = $false }; architect = 'off'
        similarExample = $false; pipeline = 'off'; goal = @{ attempts = 1 }
    }
    if ($set) { foreach ($key in $set.Keys) { $agent[$key] = $set[$key] } }
    $path = Join-Path $work "$name.json"
    [IO.File]::WriteAllText($path, (@{ agent = $agent } | ConvertTo-Json -Depth 5))
    return $path
}

# Runs one eval and returns its report.
function Invoke-Eval([string]$name, $set, [string[]]$more) {
    $arguments = $common + @('--config', (New-Settings $name $set)) + $more
    Write-Host ''
    Write-Host "=== $name ===" -ForegroundColor Cyan
    Write-Host "nexacoder $($arguments -join ' ')"
    if ($List) { return $null }
    $start = Get-Date
    & $Program @arguments | Out-Host
    # 3: the server took no more requests (no credit, not allowed in). The runs that ended before are in the report, if there are any.
    if ($LASTEXITCODE -eq 3) { $script:stopped = $name }
    elseif ($LASTEXITCODE -notin 0, 1) { throw "The eval '$name' did not run (exit code $LASTEXITCODE)." }

    # The second folder is used when the first is read-only.
    $folders = @((Join-Path $PSScriptRoot 'results'), (Join-Path ([IO.Path]::GetTempPath()) 'nexacoder-eval\results')) | Where-Object { Test-Path $_ }
    $report = Get-ChildItem $folders -Filter *.json -File | Where-Object { $_.LastWriteTime -ge $start } | Sort-Object LastWriteTime | Select-Object -Last 1
    if (-not $report -and $script:stopped) { return $null }
    if (-not $report) { throw "The eval '$name' wrote no report." }
    return $report.FullName
}

$stopped = $null
try {
    $reports = [ordered]@{}
    if ($Baseline) { $reports['off'] = $Baseline }
    elseif (@($chosen | Where-Object { -not $all[$_].Goal }).Count -gt 0) { $reports['off'] = Invoke-Eval 'off' $null @() }

    $examples = Join-Path $work 'examples'
    if ($chosen -contains 'similarExample' -and -not $List -and -not $stopped) {
        # The requests that passed so far. eval never shows a task its own record.
        $records = Join-Path (Split-Path $reports['off']) 'trajectories'
        if (-not (Test-Path $records)) { throw "similarExample needs the records of the run without options, and there is no $records." }
        Copy-Item $records $examples -Recurse
    }

    $compared = @()
    foreach ($name in $chosen) {
        if ($stopped) { break }
        $option = $all[$name]
        $more = @()
        $before = 'off'
        if ($option.Examples) { $more += @('--examples', $examples) }
        if ($option.Goal) {
            # Several attempts need a goal, so the run to compare with has one too.
            $before = 'goal'
            $more += $asGoal
            if (-not $reports.Contains('goal')) { $reports['goal'] = Invoke-Eval 'goal' $null $asGoal }
            if ($stopped) { break }
        }
        if ($option.Args) { $more += $option.Args }
        $reports[$name] = Invoke-Eval $name $option.Set $more
        if ($List -or $reports[$name]) { $compared += , @($before, $name) }
    }

    if ($List) { return }
    foreach ($pair in $compared) {
        Write-Host ''
        Write-Host "=== $($pair[0]) and $($pair[1]) ===" -ForegroundColor Cyan
        & $Program eval --compare $reports[$pair[0]] $reports[$pair[1]] | Out-Host
    }

    if ($stopped) { Write-Warning "The server took no more requests during '$stopped' (see above). Only the runs that ended before count, and nothing after it ran." }
    if (@($reports.Values | Where-Object { $_ }).Count -eq 0) { return }
    Write-Host ''
    Write-Host '=== All runs ===' -ForegroundColor Cyan
    $rows = foreach ($name in @($reports.Keys | Where-Object { $reports[$_] })) {
        $report = [IO.File]::ReadAllText($reports[$name]) | ConvertFrom-Json
        $runs = @($report.tasks | ForEach-Object { $_.runs })
        [pscustomobject]@{
            Run     = $name
            Score   = $report.score
            Passed  = "$(@($runs | Where-Object { $_.pass }).Count)/$($runs.Count)"
            Tokens  = ($runs | ForEach-Object { $_.promptTokens + $_.completionTokens } | Measure-Object -Average).Average.ToString('N0')
            Seconds = ($runs | Measure-Object seconds -Average).Average.ToString('N0')
            Report  = $reports[$name]
        }
    }
    ($rows | Format-Table -AutoSize -Wrap | Out-String -Width 220).Trim() | Out-Host
    Write-Host ''
    Write-Host 'Tokens and seconds are the average of a run. Turn on what raises the score for tokens you can pay.'
} finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
