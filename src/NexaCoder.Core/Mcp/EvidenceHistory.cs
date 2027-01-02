using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;

namespace NexaCoder.Core.Mcp
{
    public sealed class TrialCheckpoints
    {
        public const string Tool="tb_trial_timing";
        public sealed record Point(int Step,string Kind,string Result,long At,long? Used,bool Missed,bool Late);
        public Point[] Points { get; }
        public bool Repositioned { get; }
        public static async Task<TrialCheckpoints> ReadAsync(McpServerConnection server,string file,EvidenceHistory.Attempt trial,CancellationToken token)
        {
            string root=EvidenceHistory.Project(server,Tool);
            if (!PathUtil.IsUnder(root,file) || trial.Round<1) throw new IOException("Select a recorded trial in the project.");
            var args=new JsonObject {["path"]=PathUtil.Relative(root,file),["scenario"]=trial.Scenario,["round"]=trial.Round};
            var result=await server.CallAsync(Tool,args,token);
            token.ThrowIfCancellationRequested();
            if(result.IsError || root!=EvidenceHistory.Project(server,Tool)) throw new IOException("Check the trial record and connection.");
            return new TrialCheckpoints(JsonNode.Parse(result.Text)!,trial);
        }
        public TrialCheckpoints(JsonNode data,EvidenceHistory.Attempt trial)
        {
            InvalidDataException Invalid()=>new InvalidDataException("시험 기록과 일치하지 않습니다. 파일을 다시 여세요.");
            if((string?)data["schema"]!="nexa-checkpoints/1" || (string?)data["scenario"]!=trial.Scenario ||
                (int?)data["round"]!=trial.Round || (string?)data["verdict"]!=trial.Verdict ||
                data["checkpoints"] is not JsonArray items) throw Invalid();
            Repositioned=(bool?)data["positionChanged"]??throw Invalid();
            Points=items.Select(item=>{
                string Id(string key)=>(string?)item?[key] is string s && s.Length is >0 and <=40 && s.All(char.IsLetterOrDigit)?s:throw Invalid();
                var p=new Point((int?)item?["step"]??0,Id("kind"),Id("result"),(long?)item?["atUs"]??-1,
                    (long?)item?["usedUs"],(bool?)item?["missed"]??throw Invalid(),(bool?)item?["late"]??throw Invalid());
                if(p.Step<1 || p.At is <0 or >9007199254740991L || p.Used is <0 or >9007199254740991L)throw Invalid();
                return p;
            }).ToArray();
            if(Points.Select(p=>p.Step).Distinct().Count()!=Points.Length || Points.Count(p=>p.Result!="Stopped")!=trial.Steps ||
                trial.Seconds is double seconds && Math.Abs(Points.Select(p=>p.At).DefaultIfEmpty().Max()/1000000d-seconds)>0.001)
                throw Invalid();
        }
    }

    internal static class CycleSource
    {
        public static string Read(JsonNode item,bool aggregate=false)
        {
            if(item["source"]==null)return "unknown";
            if(item["source"] is JsonValue v&&v.TryGetValue<string>(out var s)&&
                (s is "unknown" or "synthetic" or "measured-loopback" || aggregate&&s=="mixed"))return s;
            throw new InvalidDataException("Invalid cycle provenance.");
        }
        public static bool Comparable(string first,string second)
            =>first==second&&(first is "synthetic" or "measured-loopback");
        public static string Label(string source)=>source+" (declared; not field-equipment certification)";
    }

    public sealed class CycleBreakdown
    {
        public const string Tool="tb_cycle_batch";
        public sealed record Entry(string Device,string Id,string Kind,int Count,double Mean,double Median,double P95,double Max);
        public sealed record Trial(string Verdict,long Elapsed);
        public string Heading { get; }
        public string Source { get; }
        public Entry[] Entries { get; }
        public Trial[] Trials { get; }

        public static async Task<JsonNode> ReadAsync(McpServerConnection server,string file,int? round,CancellationToken token)
        {
            string root=EvidenceHistory.Project(server,Tool);
            if (!PathUtil.IsUnder(root,file)) throw new IOException("Choose a batch in the connected project.");
            var args=new JsonObject {["path"]=PathUtil.Relative(root,file)};
            if(round.HasValue) args["round"]=round.Value;
            var result=await server.CallAsync(Tool,args,token);
            token.ThrowIfCancellationRequested();
            if(result.IsError || root!=EvidenceHistory.Project(server,Tool)) throw new IOException("Check the batch file and TestBench connection.");
            return JsonNode.Parse(result.Text)??throw new InvalidDataException();
        }

        public CycleBreakdown(JsonNode report)
        {
            InvalidDataException Invalid()=>new InvalidDataException("Invalid TestBench batch statistics.");
            Source=CycleSource.Read(report,true);
            string Id(JsonNode? row,string key)=>(string?)row?[key] is string s && s.Length is >0 and <=96 &&
                s.All(c=>char.IsLetterOrDigit(c) || c is '-' or '_' or '.')?s:throw Invalid();
            if(report["rounds"] is not JsonArray rounds || rounds.Count>128 || report["nodes"] is not JsonArray nodes ||
                (int?)report["timed"] is not int timed || timed<0 || timed>rounds.Count ||
                (int?)report["repetitions"] is not int planned || planned is <1 or >128) throw Invalid();
            Trials=rounds.Select(r=>new Trial(Id(r,"verdict"),(long?)r?["elapsedUs"]??-1)).ToArray();
            if(Trials.Any(t=>t.Elapsed<0 || t.Verdict is not ("Pass" or "Fail" or "Cancelled" or "Incomplete" or "Timeout")) ||
                timed>Trials.Count(t=>t.Verdict=="Pass" && t.Elapsed>0))throw Invalid();
            string status=(bool?)report["functionalPass"] switch {true=>"통과",false=>"실패",_=>"미확인"};
            Heading=$"{Id(report,"scenario")}   /   {Id(report,"version")}    •    기능 {status}    •    기록 {rounds.Count}/{planned}회    •    통계 포함 {timed}회";
            Heading+="    /    "+CycleSource.Label(Source);
            if(Source=="mixed"&&nodes.Count!=0)throw Invalid();
            Entries=nodes.Select(r=>{
                double Ms(string key)=>(double?)r?[key] is double us && us>=0 && us<=9007199254740991d ? us/1000d:throw Invalid();
                var e=new Entry(Id(r,"device"),Id(r,"id"),Id(r,"kind"),(int?)r?["count"]??0,
                    Ms("meanUs"),Ms("medianUs"),Ms("p95Us"),Ms("maxUs"));
                if(e.Count<1 || e.Count>timed || e.Mean>e.Max || e.Median>e.P95 || e.P95>e.Max)throw Invalid();
                return e;
            }).ToArray();
        }
    }

    public static class CycleReview
    {
        public const string Tool="tb_cycle_compare";
        public static async Task<string> ReadAsync(McpServerConnection server,string baseline,string candidate,CancellationToken token)
        {
            string root=EvidenceHistory.Project(server,Tool);
            if (!PathUtil.IsUnder(root,baseline) || !PathUtil.IsUnder(root,candidate))
                throw new IOException("Select records from the connected TestBench project.");
            var args=new JsonObject {["baseline"]=PathUtil.Relative(root,baseline),["candidate"]=PathUtil.Relative(root,candidate)};
            var response=await server.CallAsync(Tool,args,token);
            token.ThrowIfCancellationRequested();
            if (response.IsError || root!=EvidenceHistory.Project(server,Tool)) throw new IOException("Check the batch files and TestBench connection.");
            return Describe(JsonNode.Parse(response.Text)!);
        }

        public static string Describe(JsonNode report)
        {
            InvalidDataException Invalid()=>new InvalidDataException("Inconsistent cycle comparison.");
            if (report["limitations"] is not JsonArray reasons) throw Invalid();
            bool comparable=reasons.Count==0;
            string beforeSource=CycleSource.Read(report["baseline"]??throw Invalid(),true),afterSource=CycleSource.Read(report["candidate"]??throw Invalid(),true);
            string Summary(string side,out double? median)
            {
                var item=report[side]??throw Invalid();
                string version=(string?)item["version"]??throw Invalid();
                if (version.Length is <1 or >96 || !version.All(c=>char.IsLetterOrDigit(c) || c is '-' or '_' or '.')) throw Invalid();
                int Count(string key)=>(int?)item[key] is int n && n>=0 && n<=128?n:throw Invalid();
                int count=Count("count"),timed=Count("timed"),failed=Count("failed"),cancelled=Count("cancelled"),
                    incomplete=Count("incomplete"),excluded=Count("excluded");
                bool? pass=(bool?)item["functionalPass"];
                median=(double?)item["medianUs"];
                if (timed+failed+cancelled+incomplete+excluded!=count || (timed==0||CycleSource.Read(item,true)=="mixed")!=(!median.HasValue) ||
                    median is <=0 or >9007199254740991d || comparable && (timed!=count || count<3 || pass!=true)) throw Invalid();
                string result=pass==true?"통과":pass==false?"실패":"미확인";
                string time=median.HasValue?$"{median/1000:0.###} ms":"자료 없음";
                return $"{version}   •   기능 시험 {result}   •   중앙값 {time}\n유효 {timed}/{count}   실패 {failed}   취소 {cancelled}   미완료 {incomplete}   제외 {excluded}";
            }
            string a=Summary("baseline",out var before)+"\n"+CycleSource.Label(beforeSource),b=Summary("candidate",out var after)+"\n"+CycleSource.Label(afterSource);
            double? change=(double?)report["changePercent"];
            if (comparable!=change.HasValue || comparable && ((int)report["baseline"]!["count"]! != (int)report["candidate"]!["count"]! ||
                (!after.HasValue||!before.HasValue||Math.Abs(change!.Value-(after.Value-before.Value)*100/before.Value)>0.001))) throw Invalid();
            bool sourceComparable=CycleSource.Comparable(beforeSource,afterSource);
            if(!sourceComparable)return "Comparison withheld: provenance unknown, mixed or different.\n\n"+a+"\n\n"+b;
            var messages=reasons.Select(r=>(string?)r switch {
                "conditions_mismatch"=>"실행 조건 불일치",
                "candidate_functional_failure" or "baseline_functional_failure"=>"기능 시험 실패",
                "candidate_functional_unknown" or "baseline_functional_unknown"=>"기능 시험 미확인",
                "candidate_trial_failure" or "baseline_trial_failure"=>"실패 또는 시간 초과 발생",
                _=>"유효 반복 측정 부족"
            }).Distinct();
            string title=comparable?$"중앙값 변화율 {change:+0.##;-0.##;0}% (음수는 시간 단축)":"비교 보류 · "+string.Join(", ",messages);
            return title+"\n\n기준  "+a+"\n\n후보  "+b;
        }
    }

    public sealed class CycleTimeline
    {
        public const string Tool = "tb_cycle_analysis";
        public sealed record Segment(string Id,string Device,string Kind,long Start,long End,long Join,long Delay,bool Critical);
        public IReadOnlyList<Segment> Rows { get; }
        public long Elapsed { get; }
        public string Verdict { get; }
        public bool Eligible { get; }
        public string Source { get; }

        public static async Task<CycleTimeline> ReadAsync(McpServerConnection server,string file,CancellationToken token)
        {
            var root=EvidenceHistory.Project(server,Tool);
            if (!PathUtil.IsUnder(root,file)) throw new IOException("Choose a trace inside the TestBench project.");
            var response=await server.CallAsync(Tool,new JsonObject{["path"]=PathUtil.Relative(root,file)},token);
            token.ThrowIfCancellationRequested();
            if (response.IsError) throw new IOException(response.Text);
            if (root!=EvidenceHistory.Project(server,Tool)) throw new IOException("TestBench project changed.");
            return new CycleTimeline(JsonNode.Parse(response.Text)!);
        }

        public async Task<string> ReviewAsync(ILlmClient client,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var evidence=Rows.Select((r,i)=>new { index=i, kind=r.Kind, critical=r.Critical,
                startUs=r.Start,durationUs=r.End-r.Start,joinUs=r.Join,readyDelayUs=r.Delay }).ToArray();
            var answer=await client.CompleteAsync(new ChatRequest
            {
                Messages=new[]{
                    ChatMessage.System("Rank up to three likely contributors to observed completion time. Return only a JSON array "+
                        "of objects like [{\"index\":0,\"factor\":\"Communication\"}]. Use unique critical row indices only. "+
                        "Choose the row kind for positive duration (Processing, Communication, Synchronization, Retry), "+
                        "Join for positive joinUs or Ready for positive readyDelayUs. Join is overlap, never add it to elapsed time. "+
                        "Source is declared. Synthetic and measured-loopback evidence is not field-equipment evidence. Do not rank Pause or Warmup. Prefer larger measured intervals. Return [] if insufficient evidence. "+
                        "No changes, commands, parallelization or interlock bypass."),
                    ChatMessage.User(System.Text.Json.JsonSerializer.Serialize(new {Elapsed,Verdict,Source,evidence}))
                }
            },null,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            InvalidDataException Invalid()=>new InvalidDataException("측정 기록과 일치하지 않는 AI 응답입니다.");
            if (answer.Content.Length>4096 || JsonNode.Parse(answer.Content) is not JsonArray items || items.Count>3)
                throw Invalid();
            var seen=new HashSet<int>();
            var notes=new List<string>();
            foreach(var item in items)
            {
                if(item is not JsonObject obj || obj.Count!=2 || obj["index"] is not JsonValue value ||
                    !value.TryGetValue<int>(out int index) || index<0 || index>=Rows.Count || !seen.Add(index) ||
                    obj["factor"] is not JsonValue name || !name.TryGetValue<string>(out var factor)) throw Invalid();
                var r=Rows[index];
                if(!r.Critical || r.Kind is "Pause" or "Warmup") throw Invalid();
                long duration=factor switch { "Join"=>r.Join, "Ready"=>r.Delay, _ when factor==r.Kind=>r.End-r.Start, _=>0 };
                if(duration<=0) throw Invalid();
                var check=factor switch
                {
                    "Communication"=>"요청과 응답 시각을 대조해 전송 지연과 장비 응답 대기를 구분하세요.",
                    "Retry"=>"직전 실패 이벤트와 재시도 간격을 확인하고 정상 회차와 비교하세요.",
                    "Processing"=>"같은 입력으로 처리 구간을 반복 측정해 편차를 확인하세요.",
                    "Synchronization"=>"선행 작업 완료와 동기화 해제 시각을 대조하세요.",
                    "Join"=>"선행 작업의 완료 편차입니다. 가장 늦은 작업을 확인하세요. 전체 시간에 중복 합산하지 않습니다.",
                    "Ready"=>"실행 가능 시점 이후의 공백입니다. 대기열과 스케줄러 기록을 확인하세요.",
                    _=>throw Invalid()
                };
                notes.Add($"실측  {r.Device} / {r.Id} · {factor} · {duration/1000d:0.###} ms\n확인 사항  {check}");
            }
            return notes.Count==0?"병목 후보를 판단할 근거가 부족합니다.":
                "AI가 선정한 후보입니다. 원인과 단축 효과는 추가 검증이 필요합니다."+
                (Eligible?"":"\n이 회차는 성능 비교에서 제외됩니다.")+"\n\n"+string.Join("\n\n",notes);
        }

        public CycleTimeline(JsonNode data)
        {
            InvalidDataException Invalid()=>new InvalidDataException("Invalid TestBench timing evidence.");
            string Id(JsonNode item,string key) => (string?)item[key] is string s && s.Length is >0 and <=48 &&
                s.All(c=>char.IsLetterOrDigit(c) || c is '-' or '_' or '.') ? s : throw Invalid();
            Source=CycleSource.Read(data);
            Elapsed=(long?)data["elapsedUs"]??throw Invalid();
            Verdict=Id(data,"verdict");
            Eligible=(bool?)data["eligible"]??throw Invalid();
            if (Elapsed is <0 or >9007199254740991L || data["timeline"] is not JsonArray items ||
                items.Count is <1 or >128 || Verdict is not ("Pass" or "Fail" or "Timeout" or "Cancelled" or "Incomplete")) throw Invalid();
            var rows=new List<Segment>();
            foreach (var node in items)
            {
                var item=node??throw Invalid();
                long Time(string key)=>(long?)item[key]??throw Invalid();
                var row=new Segment(Id(item,"id"),Id(item,"device"),Id(item,"kind"),Time("startUs"),Time("endUs"),
                    Time("joinWaitUs"),Time("readyDelayUs"),(bool?)item["onCriticalPath"]??throw Invalid());
                if (row.Start<0 || row.End<row.Start || row.End>Elapsed || row.Join<0 || row.Delay<0 ||
                    row.Delay>row.Start || row.Join>row.Start-row.Delay || Time("durationUs")!=row.End-row.Start ||
                    row.Kind is not ("Processing" or "Communication" or "Synchronization" or "Retry" or "Pause" or "Warmup") ||
                    rows.Any(r=>r.Id==row.Id)) throw Invalid();
                rows.Add(row);
            }
            if (!rows.Any(r=>r.Critical && r.End==Elapsed) ||
                Eligible!=(Verdict=="Pass" && !rows.Any(r=>r.Kind is "Pause" or "Warmup"))) throw Invalid();
            Rows=rows.AsReadOnly();
        }
    }

    public sealed class EvidenceHistory
    {
        public const string Tool = "tb_evidence_report";
        public sealed record Attempt(string Scenario,int Round,string Verdict,double? Seconds,int Steps,string? Group)
        {
            public DateTimeOffset? Started { get; init; }
        }
        public sealed record Distribution(int Count, int Excluded, double? Mean, double? Median, double? P95, double? Maximum);

        // Nearest-rank P95. Failed, interrupted and untimed attempts are not successful cycle samples.
        public static Distribution Measure(IEnumerable<Attempt> trials)
        {
            var samples = new List<double>();
            int excluded = 0;
            foreach (var trial in trials)
            {
                if (trial.Verdict == "Pass" && trial.Seconds is double seconds && seconds >= 0 && !double.IsInfinity(seconds))
                    samples.Add(seconds);
                else
                    excluded++;
            }
            int n = samples.Count;
            if (n == 0) return new Distribution(0, excluded, null, null, null, null);
            samples.Sort();
            double low = samples[(n - 1) / 2], high = samples[n / 2];
            double mean = 0;
            for (int i = 0; i < n; i++) mean += (samples[i] - mean) / (i + 1);
            return new Distribution(n, excluded, mean, low + (high - low) / 2, samples[n - 1 - n / 20], samples[n - 1]);
        }

        public string Heading { get; }
        public string Summary { get; }
        public IReadOnlyList<Attempt> Trials { get; }
        public static string Project(McpServerConnection server,string tool=Tool)
        {
            int i=server.Options.Args.IndexOf("--root");
            if (server.Options.BuiltIn==null || server.Name!=BuiltInMcpRegistry.TestBench || server.Options.Url!=null ||
                i<0 || i+1>=server.Options.Args.Count || !server.IsConnected || !server.Tools.Any(t=>t.ReadOnlyHint && t.Name==tool))
                throw new InvalidOperationException("Connect the local TestBench server with report support.");
            return server.Options.Args[i+1];
        }

        public static async Task<EvidenceHistory> ReadAsync(McpServerConnection server,string file,CancellationToken token)
        {
            var root=Project(server);
            if (!PathUtil.IsUnder(root,file)) throw new IOException("Choose a record inside the connected TestBench project.");
            var response=await server.CallAsync(Tool,new JsonObject{["path"]=PathUtil.Relative(root,file)},token);
            token.ThrowIfCancellationRequested();
            if (response.IsError) throw new IOException(response.Text);
            if (root!=Project(server)) throw new IOException("TestBench project changed.");
            return new EvidenceHistory(JsonNode.Parse(response.Text)!);
        }

        public EvidenceHistory(JsonNode result)
        {
            InvalidDataException Invalid()=>new InvalidDataException("Incomplete or inconsistent TestBench history.");
            double? Number(JsonNode? node)
            {
                if(node==null)return null;
                if(node is not JsonValue value)throw Invalid();
                if(value.TryGetValue<double>(out double d))return d;
                if(value.TryGetValue<int>(out int i))return i;
                if(value.TryGetValue<long>(out long l))return l;
                if(value.TryGetValue<float>(out float f))return f;
                if(value.TryGetValue<decimal>(out decimal m))return (double)m;
                throw Invalid();
            }
            string Id(JsonNode obj,string key) => (string?)obj[key] is string id && id.Length is >0 and <=96 &&
                id.All(c=>char.IsLetterOrDigit(c) || c is '-' or '_' or '.') ? id : throw Invalid();
            if ((string?)result["schema"]!="nexa-evidence/1" || (bool?)result["containsRawPayload"]!=false ||
                result["trials"] is not JsonArray rows || rows.Count==0 || result["partial"]==null) throw Invalid();
            string? Label(JsonNode? node)
            {
                var value=(string?)node;
                if (value==null) return null;
                if (value.Length is <1 or >96 || !value.All(c=>char.IsLetterOrDigit(c) || "-_. ".IndexOf(c)>=0)) throw Invalid();
                return value;
            }
            var next=new Dictionary<string,int>(StringComparer.Ordinal);
            var trials=new List<Attempt>();
            foreach (var row in rows)
            {
                if (row==null) throw Invalid();
                var scenario=Id(row,"scenario");
                var verdict=Id(row,"verdict");
                int round=(int?)row["round"]??-1, steps=(int?)row["steps"]??-1;
                double? seconds=Number(row["seconds"]);
                if (verdict is not ("Pass" or "Fail" or "Stopped" or "Incomplete" or "Unchecked" or "NotRun") ||
                    steps<0 || seconds<0 || (seconds.HasValue && (double.IsInfinity(seconds.Value) || double.IsNaN(seconds.Value)))) throw Invalid();
                bool known=next.TryGetValue(scenario,out int expected);
                if (verdict=="NotRun" ? known || round!=0 || steps!=0 || seconds!=null : round<1 || round!=(known?expected:1)) throw Invalid();
                next[scenario]=round==0?-1:round+1;
                DateTimeOffset? started=null;
                if(row["started"] is JsonNode startNode)
                {
                    if(startNode is not JsonValue start||!start.TryGetValue<string>(out var text)||!DateTimeOffset.TryParse(text,CultureInfo.InvariantCulture,DateTimeStyles.None,out var parsed)||verdict=="NotRun")throw Invalid();
                    started=parsed;
                }
                trials.Add(new Attempt(scenario,round,verdict,seconds,steps,Label(row["group"])){Started=started});
            }
            int failed=trials.Count(t=>t.Verdict=="Fail"), retries=trials.Count(t=>t.Round>1);
            if (failed!=(int?)result["failedAttempts"] || retries!=(int?)result["retests"] || next.Count!=(int?)result["scenarioCount"]) throw Invalid();
            bool partial=(bool)result["partial"]!;
            string Coverage(string key,out double? percent)
            {
                var item=result[key]??throw Invalid();
                int? total=(int?)item["total"];
                int done=(int?)item["executed"]??-1;
                percent=Number(item["percent"]);
                if(done<0||total<0||total<done)throw Invalid();
                if(percent.HasValue)
                {
                    if(!total.HasValue||total.Value==0||double.IsNaN(percent.Value)||double.IsInfinity(percent.Value)||
                        percent.Value<0||percent.Value>100||Math.Abs(percent.Value-100d*done/total.Value)>0.000001)throw Invalid();
                    return $"{done}/{total} ({percent.Value:0.##}%)";
                }
                return "unavailable";
            }
            string nodeCoverage=Coverage("nodes",out var nodePercent),branchCoverage=Coverage("branches",out var branchPercent);
            if(!partial&&(nodePercent!=100||result["branches"]?["total"]!=null&&branchPercent!=100||
                trials.Any(t=>t.Verdict is "NotRun" or "Incomplete" or "Stopped" or "Unchecked")))throw Invalid();
            double? mean=Number(result["averageSeconds"]),max=Number(result["maximumSeconds"]);
            var measured=trials.Where(t=>t.Seconds.HasValue).Select(t=>t.Seconds!.Value).ToArray();
            bool Finite(double n)=>n>=0&&!double.IsNaN(n)&&!double.IsInfinity(n);
            bool Near(double a,double b)=>Math.Abs(a-b)<=Math.Max(1e-6,Math.Abs(b)*1e-9);
            if(mean.HasValue!=max.HasValue||mean.HasValue&&(!Finite(mean.Value)||!Finite(max!.Value)||mean.Value>max.Value||
                measured.Length==0||!Near(mean.Value,measured.Average())||!Near(max.Value,measured.Max())))throw Invalid();
            string Time(double value)=>value.ToString("0.###",CultureInfo.InvariantCulture)+" s";
            var failures=trials.Where(t=>t.Verdict=="Fail").ToArray();
            var earliest=failures.All(t=>t.Started.HasValue)?failures.OrderBy(t=>t.Started).FirstOrDefault():null;
            string firstFailure=earliest!=null?$"    •    Earliest failed trial (start) {earliest.Scenario} / round {earliest.Round}":
                failures.Length>0?"    •    Failure chronology unavailable":"";
            Trials=trials;
            var revision=Label(result["profileVersion"]);
            Heading=Id(result,"profile")+(revision==null?"":"  v"+revision)+"  /  "+Id(result,"mode")+"   •   "+((bool)result["partial"]!?"Partial results":"All scenarios");
            Summary=$"Scenarios {next.Count}    •    Failed attempts {failed}    •    Retests {retries}    •    Not run {trials.Count(t=>t.Round==0)}\n"+
                $"Steps {nodeCoverage}    •    Branches {branchCoverage}"+
                (mean.HasValue?$"    •    Overall mean {Time(mean.Value)}    •    Max {Time(max!.Value)}":"")+firstFailure;
        }
    }
}
