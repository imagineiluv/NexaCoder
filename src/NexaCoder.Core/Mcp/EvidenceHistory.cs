using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Mcp
{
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
                if (timed+failed+cancelled+incomplete+excluded!=count || (timed==0)!=(!median.HasValue) ||
                    median is <=0 or >9007199254740991d || comparable && (timed!=count || count<3 || pass!=true)) throw Invalid();
                string result=pass==true?"통과":pass==false?"실패":"미확인";
                string time=median.HasValue?$"{median/1000:0.###} ms":"자료 없음";
                return $"{version}   •   기능 시험 {result}   •   중앙값 {time}\n유효 {timed}/{count}   실패 {failed}   취소 {cancelled}   미완료 {incomplete}   제외 {excluded}";
            }
            string a=Summary("baseline",out var before),b=Summary("candidate",out var after);
            double? change=(double?)report["changePercent"];
            if (comparable!=change.HasValue || comparable && ((int)report["baseline"]!["count"]! != (int)report["candidate"]!["count"]! ||
                Math.Abs(change!.Value-(after!.Value-before!.Value)*100/before.Value)>0.001)) throw Invalid();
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

        public CycleTimeline(JsonNode data)
        {
            InvalidDataException Invalid()=>new InvalidDataException("Invalid TestBench timing evidence.");
            string Id(JsonNode item,string key) => (string?)item[key] is string s && s.Length is >0 and <=48 &&
                s.All(c=>char.IsLetterOrDigit(c) || c is '-' or '_' or '.') ? s : throw Invalid();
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
        public sealed record Attempt(string Scenario,int Round,string Verdict,double? Seconds,int Steps,string? Group);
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
                double? seconds=(double?)row["seconds"];
                if (verdict is not ("Pass" or "Fail" or "Stopped" or "Incomplete" or "Unchecked" or "NotRun") ||
                    steps<0 || seconds<0 || (seconds.HasValue && (double.IsInfinity(seconds.Value) || double.IsNaN(seconds.Value)))) throw Invalid();
                bool known=next.TryGetValue(scenario,out int expected);
                if (verdict=="NotRun" ? known || round!=0 || steps!=0 || seconds!=null : round!=(known?expected:1)) throw Invalid();
                next[scenario]=round==0?-1:round+1;
                trials.Add(new Attempt(scenario,round,verdict,seconds,steps,Label(row["group"])));
            }
            int failed=trials.Count(t=>t.Verdict=="Fail"), retries=trials.Count(t=>t.Round>1);
            if (failed!=(int?)result["failedAttempts"] || retries!=(int?)result["retests"] || next.Count!=(int?)result["scenarioCount"]) throw Invalid();
            string Coverage(string key)
            {
                var item=result[key]??throw Invalid();
                int? total=(int?)item["total"];
                int done=(int?)item["executed"]??-1;
                if (done<0 || total<done) throw Invalid();
                return total is >0 && item["percent"]!=null ? $"{done}/{total} ({100d*done/total.Value:0.##}%)" : "unavailable";
            }
            string Time(string key)=>((double?)result[key])?.ToString("0.###")+" s";
            Trials=trials;
            var revision=Label(result["profileVersion"]);
            Heading=Id(result,"profile")+(revision==null?"":"  v"+revision)+"  /  "+Id(result,"mode")+"   •   "+((bool)result["partial"]!?"Partial results":"All scenarios");
            Summary=$"Scenarios {next.Count}    •    Failed attempts {failed}    •    Retests {retries}    •    Not run {trials.Count(t=>t.Round==0)}\n"+
                $"Steps {Coverage("nodes")}    •    Branches {Coverage("branches")}"+
                (result["averageSeconds"]==null?"":$"    •    Overall mean {Time("averageSeconds")}    •    Max {Time("maximumSeconds")}");
        }
    }
}
