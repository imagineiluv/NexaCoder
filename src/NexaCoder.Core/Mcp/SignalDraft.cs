using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Mcp
{
    public sealed class SignalDraft
    {
        readonly Dictionary<string,byte[]> inputs;
        readonly Dictionary<string,string> files = new();
        readonly string map;
        readonly JsonArray evidence;
        public sealed record EvidenceRow(int Index,string Source,string Location,string Device,string Signal,
            string Address,string Format,string Connection,string Condition,string Raw,string Issues);
        public IReadOnlyList<EvidenceRow> Rows { get; }
        public static EvidenceRow[] Describe(JsonArray rows,JsonArray issues)
        {
            var flags=rows.Select(_=>new List<string>()).ToArray();
            foreach(var issue in issues)
            {
                if(issue?["indices"] is not JsonArray indices)throw new InvalidDataException("Invalid issue references.");
                foreach(var index in indices)
                {
                    int i=(int?)index??-1;
                    if(i<0 || i>=rows.Count)throw new InvalidDataException("Invalid evidence row.");
                    flags[i].Add($"{issue["field"]} · {issue["code"]}");
                }
            }
            return rows.Select((item,i)=>{
                string Field(string key)=>item?[key]?.ToString()??"";
                return new EvidenceRow(i,Field("source"),Field("location"),Field("device"),Field("signal"),Field("address"),
                    $"{Field("type")} × {Field("width")} {Field("unit")}".Trim(),
                    $"{Field("protocol")} {Field("role")} {Field("port")}".Trim(),
                    $"{Field("relation")} {Field("value")}".Trim(),Field("raw"),string.Join(", ",flags[i].Distinct()));
            }).ToArray();
        }
        public sealed record Reference(int Row,string Source,string Location,string Signal,string Address,
            string Scenario,int Step,string WorkflowTarget,int ExpectationLine,int ClientLine,string Assignment);
        public IReadOnlyList<Reference> References { get; }=Array.Empty<Reference>();

        internal static Reference[] Trace(JsonArray evidence,string scenarioJson,string workflowJson,string expectation)
        {
            var scenario=JsonNode.Parse(scenarioJson)!;
            var workflow=JsonNode.Parse(workflowJson)!;
            var lines=expectation.Replace("\r","").Split('\n');
            InvalidDataException Invalid()=>new InvalidDataException("생성된 신호, 시나리오, 워크플로우와 기대 시험이 일치하지 않습니다.");
            var plan=scenario["scenarios"]!.AsArray().Single()!;
            var steps=plan["steps"]!.AsArray();
            var trigger=workflow["metadata"]?["extensions"]?["nexa.plcemu"]?["trigger"];
            var reply=workflow["graph"]!["nodes"]!.AsArray().Single()!;
            return evidence.Select((row,index)=>{
                string Field(string key)=>(string?)row?[key]??throw Invalid();
                string signal=Field("signal"), address=Field("address"), value=Field("value");
                bool input=Field("relation") switch {"trigger"=>true,"reply"=>false,_=>throw Invalid()};
                string assignment=signal+" = "+value;
                if (value is not ("0" or "1") || (string?)scenario["signals"]?[signal]!=address) throw Invalid();
                var matches=steps.Select((s,i)=>(s,i)).Where(x=>(string?)x.s?["sig"]==signal).ToArray();
                if(matches.Length!=1 || (bool?)matches[0].s?["on"]!=(value=="1") ||
                    (string?)matches[0].s?["expect"]!=assignment)throw Invalid();
                if(input)
                {
                    if((string?)trigger?["tag"]+"."+(string?)trigger?["item"]!=signal ||
                        (string?)trigger?["value"]!=value || (string?)trigger?["op"]!="eq" ||
                        (string?)trigger?["on"]!="write" || (string?)trigger?["source"]!="client")throw Invalid();
                }
                else if ((string?)reply["typeId"]!="plc.write" || (string?)reply["id"]!="reply" ||
                    (string?)reply["properties"]?["writes"]!=assignment)throw Invalid();
                int Find(string key)
                {
                    string target=key+": '"+assignment+"'";
                    var found=lines.Select((line,i)=>(line,i)).Where(x=>x.line.Trim()==target).ToArray();
                    return found.Length==1?found[0].i+1:throw Invalid();
                }
                return new Reference(index,Field("source"),Field("location"),signal,address,(string)plan["id"]!,
                    matches[0].i+1,input?"metadata.extensions.nexa.plcemu.trigger":"node:reply",
                    Find(input?"when":"then"),Find(input?"- write":"- wait"),assignment);
            }).ToArray();
        }

        public string LinkedPreview(int row)
        {
            var link=References[row];
            var plan=JsonNode.Parse(files["scenario.json"])!["scenarios"]![0]!["steps"]![link.Step-1];
            var graph=JsonNode.Parse(files["workflows/reply.workflow"])!;
            var target=link.WorkflowTarget=="node:reply"?graph["graph"]!["nodes"]![0]:
                graph["metadata"]!["extensions"]!["nexa.plcemu"]!["trigger"];
            var yaml=files["reply.expect.yaml"].Replace("\r","").Split('\n');
            return $"{link.Source}  ·  {link.Location}  →  {link.Signal} ({link.Address})\n\n"+
                $"scenario.json  ·  {link.Scenario}  ·  {link.Step}단계\n{plan}\n\n"+
                $"workflows/reply.workflow  ·  {link.WorkflowTarget}\n{target}\n\n"+
                $"reply.expect.yaml\n{link.ExpectationLine}  {yaml[link.ExpectationLine-1]}\n{link.ClientLine}  {yaml[link.ClientLine-1]}";
        }

        public IReadOnlyList<string> Sources { get; }
        public string Review { get; }
        public bool Valid => files.Count != 0;

        internal static byte[] Read(string path)
        {
            if (!PathUtil.IsSafePath(path) || new FileInfo(path).Length > 4194304)
                throw new IOException("Unsafe or oversized source.");
            return File.ReadAllBytes(path);
        }

        internal SignalDraft(Dictionary<string,byte[]> sources,string mapPath,JsonNode result,JsonArray rows)
        {
            inputs = sources;
            evidence = rows;
            Sources = rows.Select((n,i) => $"[{i}] {n!["source"]} • {n["location"]} • {n["device"]} {n["signal"]} → {n["address"]} • {n["type"]} × {n["width"]} {n["unit"]} • {n["protocol"]} {n["role"]} {n["port"]} • {n["relation"]} = {n["value"]} • {n["raw"]}").ToArray();
            map = mapPath;
            if ((string?)result["schema"] != "nexa-signals/1" || (bool?)result["saved"] != false ||
                (bool?)result["executed"] != false || !JsonNode.DeepEquals(rows,result["rows"]))
                throw new InvalidDataException("Invalid source evidence returned.");
            Rows=Describe(rows,result["issues"]!.AsArray());
            var lines = rows.Select((n,i) => $"[{i}] {n!["source"]} • {n["location"]} • {n["raw"]}").ToList();
            foreach (var problem in result["issues"]!.AsArray())
                lines.Add($"{problem!["field"]} • {problem["code"]} • rows {problem["indices"]}");
            lines.Add(result["diagnostics"]?.ToString() ?? "");
            if (result["workflowValid"]?.GetValue<bool>() == true && result["issues"]!.AsArray().Count == 0)
            {
                files.Add("scenario.json",result["draft"]!.GetValue<string>());
                files.Add("emulator.yaml",result["settings"]!.GetValue<string>());
                files.Add("workflows/reply.workflow",result["workflow"]!.GetValue<string>());
                files.Add("reply.expect.yaml",result["expectation"]!.GetValue<string>());
                files.Add("evidence.json",new JsonObject { ["schema"]="nexa-signals/1", ["rows"]=rows.DeepClone() }.ToString());
                References=Trace(rows,files["scenario.json"],files["workflows/reply.workflow"],files["reply.expect.yaml"]);
                files.Add("signal-links.json",JsonSerializer.Serialize(new {schema="nexa-signal-links/1",references=References},
                    new JsonSerializerOptions {WriteIndented=true,PropertyNamingPolicy=JsonNamingPolicy.CamelCase}));
                foreach (var pair in files) lines.Add(pair.Key+"\n"+pair.Value);
            }
            Review = string.Join("\n",lines);
        }

        public static async Task<SignalDraft> PreviewAsync(McpServerConnection server,string map,string[] paths,
            Func<string,Stream,CancellationToken,IEnumerable<Dictionary<string,string>>> extract,CancellationToken token)
        {
            int i = server.Options.Args.IndexOf("--root");
            if (server.Options.BuiltIn == null || server.Name != BuiltInMcpRegistry.TestBench ||
                server.Options.Url != null || i < 0 || i+1 >= server.Options.Args.Count || !server.IsConnected ||
                !server.Tools.Any(t => t.ReadOnlyHint && t.Name == "tb_spec_preview"))
                throw new InvalidOperationException("Connect an updated local TestBench server.");
            string root = server.Options.Args[i+1];
            if (!PathUtil.IsUnder(root,map) || paths.Length is <1 or >8) throw new IOException("Select a project MAP and 1–8 sources.");
            var sources = new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase) { [map]=Read(map) };
            var rows = new JsonArray();
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                var bytes = Read(path);
                sources.Add(path,bytes);
                using var input = new MemoryStream(bytes,false);
                foreach (var row in extract(Path.GetFileName(path),input,token))
                {
                    if (rows.Count >= 128) throw new IOException("Select at most 128 signal rows.");
                    rows.Add(JsonSerializer.SerializeToNode(row));
                }
            }
            return await CheckAsync(server,map,sources,rows,root,token);
        }

        public async Task<SignalDraft> SelectAsync(McpServerConnection server,int[] keep,CancellationToken token)
        {
            int index = server.Options.Args.IndexOf("--root");
            if (server.Options.BuiltIn == null || server.Name != BuiltInMcpRegistry.TestBench || server.Options.Url != null ||
                index < 0 || index+1 >= server.Options.Args.Count || !server.IsConnected ||
                !server.Tools.Any(t => t.ReadOnlyHint && t.Name == "tb_spec_preview"))
                throw new InvalidOperationException("Reconnect the local TestBench server.");
            var root = server.Options.Args[index+1];
            if (!PathUtil.IsUnder(root,map) || keep.Length == 0 || keep.Any(i => i < 0 || i >= evidence.Count))
                throw new IOException("Select signal evidence inside this project.");
            VerifySources();
            var selected = new JsonArray();
            var omitted = new JsonArray();
            for (int i=0;i<evidence.Count;i++)
                (keep.Contains(i) ? selected : omitted).Add(evidence[i]!.DeepClone());
            var revised = await CheckAsync(server,map,inputs,selected,root,token);
            if (revised.Valid && omitted.Count != 0) revised.files.Add("excluded-evidence.json",omitted.ToString());
            return revised;
        }

        static async Task<SignalDraft> CheckAsync(McpServerConnection server,string map,Dictionary<string,byte[]> sources,
            JsonArray rows,string root,CancellationToken token)
        {
            var document = new JsonObject { ["schema"]="nexa-signals/1",["rows"]=rows };
            var response = await server.CallAsync("tb_spec_preview",new JsonObject
                { ["json"]=document.ToJsonString(),["map"]=PathUtil.Relative(root,map) },token);
            token.ThrowIfCancellationRequested();
            if (response.IsError) throw new IOException(response.Text);
            return new SignalDraft(sources,map,JsonNode.Parse(response.Text)!,rows);
        }

        void VerifySources()
        {
            foreach (var entry in inputs)
                if (!Read(entry.Key).SequenceEqual(entry.Value)) throw new IOException("Source changed. Preview again.");
        }

        public sealed record SignalDiff(string Signal,string? Before,string After,string Status);
        public sealed class MergePreview
        {
            readonly string path;
            readonly byte[] snapshot;
            readonly SignalDraft draft;
            readonly string? candidate;
            public IReadOnlyList<SignalDiff> Changes { get; }
            public string? Problem { get; }
            public bool CanSave=>Problem==null && candidate!=null;
            public string Summary=>string.Join("\n",Changes.Select(c=>$"{c.Status}   {c.Signal}   {c.Before??"—"} → {c.After}"))+
                "\n\n"+(Problem??(CanSave?"신호 주소만 반영합니다. 기존 단계와 통신 설정은 유지됩니다.":"모든 신호가 동일합니다."));

            internal static (SignalDiff[] Rows,string? Problem,string? Json) Compare(JsonObject profile,JsonObject incoming)
            {
                if((string?)profile["schema"]!="nexa-scenario/0.1" || profile["signals"] is not JsonObject signals ||
                    incoming["signals"] is not JsonObject proposed || proposed.Count==0 ||
                    (string?)profile["id"] is not string id || id!=(string?)incoming["id"])
                    throw new InvalidDataException("같은 장비의 TestBench 사양서 프로필을 선택하세요.");
                var copy=profile.DeepClone().AsObject();
                var rows=new List<SignalDiff>();
                string? problem=null;
                if(profile["links"] is not JsonArray links || links.Count!=1 || (string?)links[0]?["kind"]!="mc3e" ||
                    (bool?)links[0]?["signals"]!=true || (string?)links[0]?["address"]!=(string?)incoming["links"]?[0]?["address"])
                    problem="PLC 연결 대상 또는 포트가 다릅니다. 연결 설정을 먼저 확인하세요.";
                foreach(var pair in proposed)
                {
                    string next=(string?)pair.Value??throw new InvalidDataException();
                    string? before=(string?)signals[pair.Key];
                    bool collision=signals.Any(s=>s.Key!=pair.Key &&
                        (string.Equals(s.Key,pair.Key,StringComparison.OrdinalIgnoreCase) ||
                        string.Equals((string?)s.Value,next,StringComparison.OrdinalIgnoreCase))) ||
                        proposed.Any(s=>s.Key!=pair.Key && string.Equals((string?)s.Value,next,StringComparison.OrdinalIgnoreCase));
                    if(collision)problem="이미 사용 중인 신호명 또는 주소가 있습니다.";
                    rows.Add(new SignalDiff(pair.Key,before,next,collision?"충돌":before==null?"추가":before==next?"유지":"변경"));
                    copy["signals"]![pair.Key]=next;
                }
                return (rows.ToArray(),problem,problem!=null || JsonNode.DeepEquals(profile,copy)?null:
                    copy.ToJsonString(new JsonSerializerOptions{WriteIndented=true}));
            }

            internal MergePreview(SignalDraft draft,string path)
            {
                this.draft=draft;
                this.path=path;
                draft.VerifySources();
                snapshot=Read(path);
                var profile=JsonNode.Parse(System.Text.Encoding.UTF8.GetString(snapshot).TrimStart('\uFEFF'))!.AsObject();
                var incoming=JsonNode.Parse(draft.files["scenario.json"])!.AsObject();
                (Changes,Problem,candidate)=Compare(profile,incoming);
            }

            public sealed record Impact(string Signal,string Before,string After,IReadOnlyList<SignalChange.Use> Uses);
            McpServerConnection? reviewedServer;
            public async Task<IReadOnlyList<Impact>> InspectAsync(McpServerConnection server,Func<bool> allowed,CancellationToken token)
            {
                reviewedServer=null;
                if(!CanSave || !allowed())throw new InvalidOperationException("신호 영향 분석 권한을 확인하세요.");
                draft.VerifySources();
                if(!Read(path).SequenceEqual(snapshot))throw new IOException("프로필이 변경되었습니다. 다시 비교하세요.");
                var graph=new WorkflowGraph(System.Text.Encoding.UTF8.GetString(snapshot).TrimStart('\uFEFF'));
                var impacts=new List<Impact>();
                foreach(var change in Changes.Where(c=>c.Before!=null && c.Before!=c.After))
                {
                    token.ThrowIfCancellationRequested();
                    if(!allowed())throw new InvalidOperationException("TestBench 연결 또는 권한이 변경되었습니다.");
                    var report=await SignalChange.AnalyzeAsync(server,graph,change.Signal,change.After,token);
                    if(!string.Equals(report.Draft.AddressOf(change.Signal),change.After,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("분석된 주소가 선택한 주소와 다릅니다.");
                    impacts.Add(new Impact(change.Signal,change.Before!,change.After,report.Uses));
                }
                if(!allowed() || !Read(path).SequenceEqual(snapshot))throw new IOException("프로필 또는 연결이 변경되었습니다.");
                reviewedServer=server;
                return impacts;
            }

            public async Task SaveAsync(McpServerConnection server,string destination,Func<bool> allowed,CancellationToken token)
            {
                if(reviewedServer!=server || !CanSave || !allowed() || File.Exists(destination) || Directory.Exists(destination))
                    throw new IOException("검증 권한과 새 파일명을 확인하세요.");
                var report=await ScenarioValidation.CheckAsync(server,candidate!,token);
                if(report.DeviceConflictCount>0)throw new InvalidDataException(report.DeviceIssues);
                string temp=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
                try
                {
                    File.WriteAllText(temp,candidate!);
                    token.ThrowIfCancellationRequested();
                    draft.VerifySources();
                    if(!allowed() || !Read(path).SequenceEqual(snapshot))throw new IOException("원본 또는 연결이 변경되었습니다. 다시 비교하세요.");
                    File.Move(temp,destination);
                }
                finally { if(File.Exists(temp))File.Delete(temp); }
            }
        }

        public MergePreview PreviewMerge(string path)
        {
            if(!Valid)throw new InvalidOperationException("신호를 먼저 검증하세요.");
            return new MergePreview(this,path);
        }

        public void Export(string destination)
        {
            if (!Valid || Directory.Exists(destination) || File.Exists(destination))
                throw new IOException("Choose a new folder for a validated draft.");
            VerifySources();
            string parent = Path.GetDirectoryName(Path.GetFullPath(destination))!;
            if (!Directory.Exists(parent)) throw new IOException("Choose an existing parent directory.");
            var temp = Path.Combine(parent,".draft-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                Directory.CreateDirectory(Path.Combine(temp,"workflows"));
                foreach (var pair in files) File.WriteAllText(Path.Combine(temp,pair.Key),pair.Value);
                File.WriteAllBytes(Path.Combine(temp,"map.xml"),inputs[map]);
                Directory.Move(temp,destination);
            }
            finally
            {
                if (Directory.Exists(temp))
                {
                    foreach (var name in files.Keys.Concat(new[]{"map.xml"})) File.Delete(Path.Combine(temp,name));
                    var flows = Path.Combine(temp,"workflows");
                    if (Directory.Exists(flows)) Directory.Delete(flows);
                    Directory.Delete(temp);
                }
            }
        }
    }
}
