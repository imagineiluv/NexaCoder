using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace NexaCoder.Core.Mcp
{
    public sealed class QualityLibrary
    {
        readonly Dictionary<string,string> files = new(StringComparer.OrdinalIgnoreCase);
        public string Json { get; }
        public string Summary => string.Join("\n",files.Keys);

        static string Read(string file)
        {
            if (!Files.PathUtil.IsSafePath(file) || !file.EndsWith(".workflow",StringComparison.OrdinalIgnoreCase)
                || new FileInfo(file).Length > 1048576) throw new IOException("Select local workflows up to 1 MiB.");
            return File.ReadAllText(file,new System.Text.UTF8Encoding(false,true));
        }

        public QualityLibrary(string[] paths)
        {
            if (paths.Length is <1 or >32) throw new IOException("Select 1–32 subflows.");
            int size=0;
            var docs=new JsonArray();
            var ids=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in paths)
            {
                string text=Read(file);
                if ((size+=text.Length)>1048576) throw new IOException("Select at most 1 MiB of workflow text.");
                var doc=JsonNode.Parse(text)!;
                var id=(string?)doc["metadata"]?["id"];
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(id!)) throw new InvalidDataException("Missing or duplicate subflow ID.");
                files.Add(file,text);
                docs.Add(doc);
            }
            Json=docs.ToJsonString();
            if (Json.Length>1048576) throw new IOException("Encoded workflow library exceeds 1 MiB.");
        }

        public QualityLibrary AfterSave(string file,string saved)
        {
            if (!files.ContainsKey(file)) throw new IOException("Unselected subflow.");
            var next = new QualityLibrary(files.Keys.ToArray());
            foreach (var pair in files)
            {
                string expected = string.Equals(file,pair.Key,StringComparison.OrdinalIgnoreCase) ? saved : pair.Value;
                if (Files.TextFile.NormalizeNewLines(next.files[pair.Key])!=Files.TextFile.NormalizeNewLines(expected))
                    throw new IOException("Unexpected source change. Reload the subflows.");
            }
            return next;
        }

        public void Verify()
        {
            foreach (var pair in files)
                if (Read(pair.Key)!=pair.Value) throw new IOException("Reload changed subflow "+pair.Key);
        }

        public (string File,string Node) Resolve(string root,string qualified)
        {
            Verify();
            var path=qualified.Split('/');
            if (path.Length is <2 or >9) throw new InvalidDataException("Choose a nested diagnostic.");
            var current=JsonNode.Parse(root)!;
            string file="";
            foreach (var part in path.Take(path.Length-1))
            {
                var call=(current["graph"]??current)["nodes"]!.AsArray().Single(n=>(string?)n!["id"]==part)!;
                if ((string?)call["typeId"] is not ("flow.call" or "flow.repeat"))
                    throw new InvalidDataException("Expected a call site.");
                string key=call["properties"]!["workflow"]!.GetValue<string>().Trim();
                var docs=files.Select(p=>(p.Key,Doc:JsonNode.Parse(p.Value)!)).ToArray();
                bool Match(JsonNode d,string field) => string.Equals((string?)d["metadata"]?[field],key,StringComparison.OrdinalIgnoreCase);
                var next=docs.Any(p=>Match(p.Doc,"id")) ? docs.Single(p=>Match(p.Doc,"id")) : docs.Single(p=>Match(p.Doc,"name"));
                current=next.Doc;
                file=next.Key;
            }
            return (file,path.Last());
        }
    }

    public sealed class QualityDecisions
    {
        readonly string folder;
        public string Revision { get; }
        static string Digest(string value)=>Files.BackupStore.HashBytes(System.Text.Encoding.UTF8.GetBytes(value));

        public QualityDecisions(string workflow,string text,string? specification,string? requirements,QualityLibrary? library)
            : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NexaCoder","QualityReviews"),
                workflow,text,specification,requirements,library?.Summary,library?.Json) {}

        internal QualityDecisions(string root,string workflow,string text,string? specification,string? requirements,string? paths,string? library)
        {
            Revision=Digest(JsonSerializer.Serialize(new[]{Path.GetFullPath(workflow),text,specification,requirements,paths,library}));
            folder=Path.Combine(root,Revision);
        }

        public sealed record Decision(int Number,bool Excepted,string Reason,DateTimeOffset Time);
        string Prefix(QualityReport.Finding item)=>Digest(item.Key);
        public Decision[] Read(QualityReport.Finding item)
        {
            if (!Directory.Exists(folder)) return Array.Empty<Decision>();
            var history=new List<Decision>();
            var prefix=Prefix(item);
            foreach(var file in Directory.EnumerateFiles(folder,prefix+"-*.json").OrderBy(p=>p,StringComparer.Ordinal))
            {
                if (new FileInfo(file).Length>16384) throw new InvalidDataException("예외 기록 크기를 확인하세요.");
                var data=JsonNode.Parse(File.ReadAllText(file))!;
                int number=history.Count+1;
                if ((string?)data["scope"]!=Revision || (string?)data["finding"]!=prefix ||
                    Path.GetFileName(file)!=prefix+"-"+number.ToString("D6")+".json" ||
                    (bool)data["excepted"]! != (number%2==1))
                    throw new InvalidDataException("예외 기록 순서와 적용 범위를 확인하세요.");
                history.Add(new Decision(number,(bool)data["excepted"]!,(string)data["reason"]!,data["time"]!.GetValue<DateTimeOffset>()));
            }
            return history.ToArray();
        }

        public void Record(QualityReport.Finding item,int expected,string reason)
        {
            reason=reason.Trim();
            if (reason.Length<1 || reason.Length>1000) throw new ArgumentException("근거를 1~1000자로 입력하세요.");
            if (Read(item).Length!=expected) throw new IOException("기록이 바뀌었습니다. 다시 검토하세요.");
            Directory.CreateDirectory(folder);
            string prefix=Prefix(item);
            string target=Path.Combine(folder,prefix+"-"+(expected+1).ToString("D6")+".json");
            string temp=target+"."+Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp,JsonSerializer.Serialize(new {scope=Revision,finding=prefix,excepted=expected%2==0,reason,time=DateTimeOffset.UtcNow}));
                File.Move(temp,target);
            }
            finally { if(File.Exists(temp)) File.Delete(temp); }
        }
    }

    public sealed class QualityReport
    {
        public sealed record Finding(string Rule,string Severity,string[] Nodes,string Reason)
        {
            internal string Key => JsonSerializer.Serialize(new { Rule,Severity,Nodes,Reason });
        }
        public sealed record Change(Finding Item,string State)
        {
            public bool Excepted { get; set; }
            public bool IsCurrent => State is not ("No longer reported" or "Not assessed (partial)");
            public override string ToString() => (Excepted?"[예외 기록] ":"")+$"{State} • {Item.Severity} • {Item.Rule} • {string.Join(" → ",Item.Nodes)} • {Item.Reason}";
        }
        public string Limits { get; }
        public bool Truncated { get; }
        readonly Finding[] findings;

        internal QualityReport(JsonNode data)
        {
            if ((string?)data["runner"]!="plc" || (bool?)data["executed"]!=false || (bool?)data["saved"]!=false)
                throw new InvalidDataException("Expected offline PLC diagnostics.");
            Truncated=data["truncated"]!.GetValue<bool>();
            Limits=data["limits"]!.GetValue<string>();
            findings=data["findings"]!.AsArray().Select(n=>new Finding(n!["rule"]!.GetValue<string>(),
                n["severity"]!.GetValue<string>(),n["nodes"]!.AsArray().Select(x=>x!.GetValue<string>()).ToArray(),
                n["reason"]!.GetValue<string>())).ToArray();
            if (findings.Length>200 || findings.Any(f=>f.Severity is not ("error" or "warning" or "review") || f.Nodes.Length==0))
                throw new InvalidDataException("Unexpected quality result.");
        }

        public IEnumerable<Change> Compare(QualityReport? previous)
        {
            var old = (previous?.findings ?? Array.Empty<Finding>()).GroupBy(f=>f.Key).ToDictionary(g=>g.Key,g=>g.First());
            foreach (var finding in findings)
                yield return new Change(finding,old.Remove(finding.Key) ? "Existing" :
                    previous==null || previous.Truncated ? "Found" : "New");
            foreach (var item in old.Values) yield return new Change(item,Truncated?"Not assessed (partial)":"No longer reported");
        }

        public (bool Allowed,string Summary) ReviewProposal(QualityReport baseline)
        {
            var delta=Compare(baseline).ToArray();
            bool complete=!Truncated && !baseline.Truncated;
            bool error=delta.Any(c=>c.State=="New" && string.Equals(c.Item.Severity,"error",StringComparison.OrdinalIgnoreCase));
            var title=!complete?"검사 결과가 일부만 반환되어 적용할 수 없습니다.":
                error?"새 오류가 있어 적용할 수 없습니다.":"정적 검사 비교 완료";
            return (complete && !error,title+"\n"+baseline.findings.Length+" → "+findings.Length+
                "  ·  새 진단 "+delta.Count(c=>c.State=="New")+"  ·  더 이상 보고되지 않음 "+delta.Count(c=>c.State=="No longer reported")+
                "\n"+Limits+"\n"+string.Join("\n",delta.OrderBy(c=>c.State=="Existing"?1:0)));
        }

        public static string ReadRequirements(string path)
        {
            if (!Files.PathUtil.IsSafePath(path) || new FileInfo(path).Length>32768)
                throw new IOException("Choose a local specification up to 32 KiB.");
            var text = File.ReadAllText(path,new System.Text.UTF8Encoding(false,true));
            var doc = JsonNode.Parse(text);
            if ((string?)doc?["schema"]!="nexa-interlocks/1" || doc?["rules"] is not JsonArray rules || rules.Count is <1 or >64)
                throw new InvalidDataException("Expected nexa-interlocks/1 with 1–64 rules.");
            return text;
        }

        public static async Task<QualityReport> CheckAsync(McpServerConnection server,string text,CancellationToken token,string? interlocks=null,QualityLibrary? library=null)
        {
            if (!server.IsConnected || server.Name!=BuiltInMcpRegistry.TestBench || server.Options.BuiltIn==null ||
                server.Options.Url!=null || !server.Tools.Any(t=>t.Name=="tb_workflow_quality" && t.ReadOnlyHint))
                throw new InvalidOperationException("Connect an updated local TestBench MCP server.");
            var args = new JsonObject { ["json"]=text };
            if (interlocks!=null) args["interlocks"]=interlocks;
            if (library!=null) { library.Verify(); args["subflows"]=library.Json; }
            var response = await server.CallAsync("tb_workflow_quality",args,token);
            token.ThrowIfCancellationRequested();
            if (response.IsError) throw new IOException(response.Text);
            var result = JsonNode.Parse(response.Text)!;
            if (interlocks!=null && (int?)result["interlockCount"]!=JsonNode.Parse(interlocks)!["rules"]!.AsArray().Count)
                throw new InvalidDataException("The server did not confirm all interlock checks.");
            library?.Verify();
            if (library!=null && (int?)result["subflowCount"]!=JsonNode.Parse(library.Json)!.AsArray().Count)
                throw new InvalidDataException("Server did not confirm the subflow library.");
            return new QualityReport(result);
        }
    }
}
