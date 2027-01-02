using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Mcp
{
    public sealed class MapRelocation
    {
        public sealed record Reference(string File,string Flow,string Node,string Kind,bool Exact)
        {
            public string? Section { get; init; }
            public int? Index { get; init; }
            public string Group=>!Exact?"검토 후보":Kind=="expectation"?"기대 시험":
                Kind.StartsWith("calls ",StringComparison.Ordinal)?"간접 호출":"직접 참조";
            public string Location=>Section==null?Node:$"{Section}[{Index}] · {Node}";
        }
        readonly Dictionary<string,(string Path,string Hash)> sources=new(StringComparer.OrdinalIgnoreCase);

        public string SourceOf(Reference hit)
        {
            if(!sources.TryGetValue(hit.File,out var source) || !PathUtil.IsSafePath(source.Path))
                throw new IOException("분석한 원본 파일을 확인하세요.");
            var bytes=SignalDraft.Read(source.Path);
            if(BackupStore.HashBytes(bytes)!=source.Hash)throw new IOException("파일이 변경되었습니다. 다시 분석하세요.");
            var text=TextFile.Decode(bytes).Text;
            if(!source.Path.EndsWith(".workflow",StringComparison.OrdinalIgnoreCase))return text;
            return NodeSource(text,hit.Node);
        }

        internal static string NodeSource(string text,string node)
        {
            var doc=JsonNode.Parse(text)!;
            var candidates=(doc["graph"]??doc)["nodes"]!.AsArray().Where(n=>(string?)n?["id"]==node).ToList();
            if(node=="trigger" && doc["metadata"]?["extensions"]?["nexa.plcemu"]?["trigger"] is JsonObject trigger)
                candidates.Add(trigger);
            if(candidates.Count!=1)throw new InvalidDataException("원본에서 노드를 하나로 특정할 수 없습니다.");
            return candidates[0]!.ToString();
        }

        public IReadOnlyList<Reference> References { get; }
        public string Summary { get; }
        public string[] MissingWorkflows { get; private set; } = Array.Empty<string>();
        public bool IncompleteScope { get; private set; }
        public string RegressionSummary { get; }
        public string? AfterSaveSelection { get; }

        internal static (string Summary,string? Selection) Regression(JsonNode report)
        {
            if ((bool?)report["workflowScope"]?["complete"] == false) return ("장비 워크플로우 확인 필요 · 전체 시험 권장",null);
            if (report["regression"] is not JsonObject plan) return ("",null);
            string Ids(string key) => string.Join(",",plan[key]!.AsArray().Select(n => n!.GetValue<int>().ToString(System.Globalization.CultureInfo.InvariantCulture)));
            string guards = Ids("guards");
            string context = $"Keep all run and client steps and never checks [{guards}].";
            if (report["hits"] is JsonArray hits && hits.Any(h=>(bool?)h?["exact"]==false &&
                ((string?)h?["kind"] is string k && (k.StartsWith("dynamic",StringComparison.Ordinal) || k=="unresolved call" || k.StartsWith("possible ",StringComparison.Ordinal)))))
                return ("동적 참조 또는 미확인 호출이 있어 전체 시험을 권장합니다. "+context,null);
            if (plan["fullSuite"]!.GetValue<bool>())
                return ("Run full suite • " + string.Join(", ",plan["reasons"]!.AsArray().Select(n => n!.ToString())) + "\n" + context,null);
            string ids = Ids("selected");
            if (ids.Length == 0) return ("No direct test matches. Review indirect effects and run the full suite.",null);
            string revision = plan["revision"]!.GetValue<string>();
            if (report["patches"] is JsonArray changes)
                foreach (var edit in changes)
                    if (edit!["file"]!.GetValue<string>() == plan["file"]!.GetValue<string>())
                        revision = edit["targetRevision"]!.GetValue<string>();
            if (!System.Text.RegularExpressions.Regex.IsMatch(revision,@"\A[a-fA-F0-9]{64}\z"))
                throw new InvalidDataException("Invalid suite revision.");
            return ($"Suggested expectation IDs [{ids}] of {plan["count"]}. {context}",revision + ":" + ids);
        }

        public bool Applied { get; private set; }
        readonly MapFileSet edits;
        public IReadOnlyList<string> Changes => edits.Preview;

        static string Head(string text,string block)
        {
            using var reader = System.Xml.XmlReader.Create(new StringReader(text),new System.Xml.XmlReaderSettings
                { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
            string? result = null;
            while (reader.Read())
                if (reader.NodeType == System.Xml.XmlNodeType.Element && reader.Name == "Block" && reader.GetAttribute("DeviceCode") != null &&
                    (reader.GetAttribute("Name") ?? reader.GetAttribute("Key")) == block)
                {
                    if (result != null) throw new InvalidDataException("Ambiguous MAP block.");
                    result = reader.GetAttribute("HeadDevice");
                }
            return result ?? throw new InvalidDataException("MAP block missing.");
        }

        static string Hash(string value) => BackupStore.HashBytes(Encoding.UTF8.GetBytes(value)).ToLowerInvariant();
        static string ReadHash(string path)
        {
            if (!PathUtil.IsSafePath(path) || new FileInfo(path).Length > 4194304) throw new IOException("Unsafe or oversized input.");
            return BackupStore.HashBytes(File.ReadAllBytes(path));
        }

        internal MapRelocation(string path,Dictionary<string,string> files,JsonNode report,string block,string backup)
        {
            (RegressionSummary,AfterSaveSelection) = Regression(report);
            edits = new MapFileSet(files,backup);


            var bytes = File.ReadAllBytes(path);
            var text = TextFile.Decode(bytes);
            var original = text.Text;
            var format = text.Format;
            if (BackupStore.HashBytes(bytes) != files[path] || !TextFile.Encoded(original,format).SequenceEqual(bytes))
                throw new IOException("MAP changed or has mixed line endings. Reopen a consistent revision.");
            var move = report["move"]!.AsObject();
            string Field(string name) => move[name]!.GetValue<string>();
            if (move["conflicts"] is not JsonArray conflicts || conflicts.Count != 0)
                throw new InvalidDataException("Address range overlaps • " + move["conflicts"]);
            if (Field("block") != block || Field("sourceRevision") != Hash(original) ||
                report["saved"]?.GetValue<bool>() != false || report["executed"]?.GetValue<bool>() != false)
                throw new InvalidDataException("MAP response does not match the selected source.");
            int offset = move["offset"]!.GetValue<int>();
            string old = Field("original"), replacement = Field("replacement");
            if (old.Length == 0 || offset < 0 || offset > original.Length-old.Length ||
                original.Substring(offset,old.Length) != old || replacement.Length == 0 ||
                replacement.Any(c => !Uri.IsHexDigit(c))) throw new InvalidDataException("Invalid MAP patch.");
            var draft = original.Remove(offset,old.Length).Insert(offset,replacement);
            if (Head(original,block) != old || Head(draft,block) != replacement || Hash(draft) != Field("targetRevision")) throw new InvalidDataException("Target revision mismatch.");
            edits.Prepare(path,bytes,TextFile.Encoded(draft,format));
            References = report["hits"]!.AsArray().Select(r => new Reference(r!["file"]!.GetValue<string>(),
                r["flow"]!.GetValue<string>(),r["node"]!.GetValue<string>(),r["kind"]!.GetValue<string>(),
                r["exact"]!.GetValue<bool>()){Section=(string?)r["section"],Index=(int?)r["index"]}).ToArray();
            Summary = $"{report["device"]} → {block}    {Field("before")} → {Field("after")}    {move["points"]} points\n" +
                $"Items • {string.Join(", ",move["items"]!.AsArray().Select(n => n!.ToString()))}\n" +
                "Only the selected MAP address changes. Review dynamic references and run the full suite for unselected files.";
        }

        private MapRelocation(string map,string config,string root,Dictionary<string,string> files,JsonNode report,
            string block,string name,string backup)
        {
            if (report["saved"]?.GetValue<bool>() != false || report["executed"]?.GetValue<bool>() != false)
                throw new InvalidDataException("Invalid rename preview.");
            (RegressionSummary,AfterSaveSelection) = Regression(report);
            edits = new MapFileSet(files,backup);
            edits.Rename(root,map,config,block,name,report["patches"]!.AsArray());
            References = report["hits"]!.AsArray().Select(r => new Reference(r!["file"]!.GetValue<string>(),
                r["flow"]!.GetValue<string>(),r["node"]!.GetValue<string>(),r["kind"]!.GetValue<string>(),
                r["exact"]!.GetValue<bool>()){Section=(string?)r["section"],Index=(int?)r["index"]}).ToArray();
            var tests = References.Where(r => r.Kind == "expectation").Select(r => r.Flow).Distinct().ToArray();
            Summary = $"{report["device"]} • {block} → {name} • {Changes.Count} edits\n" +
                "Affected expectations • " + (tests.Length == 0 ? "none identified" : string.Join(", ",tests)) +
                "\nOnly listed edits will be saved. Review dynamic and unselected references and run the full suite.";
        }

        private Action? checkInventory;
        private bool isRename;

        internal static void CheckInventory(string directory,string[] expected)
        {
            const string message = "워크플로우 목록이 변경되었습니다. 영향 분석을 다시 실행하세요.";
            for (var parent = new DirectoryInfo(directory); parent != null; parent = parent.Parent)
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException(message);

            var remaining = new HashSet<string>(expected.Select(Path.GetFullPath),StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(directory,"*.workflow",SearchOption.TopDirectoryOnly))
                if (!remaining.Remove(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException(message);
            if (remaining.Count != 0) throw new IOException(message);
        }

        public void Commit(bool undo)
        {
            if (Applied != undo) throw new InvalidOperationException("Preview again.");
            if (!undo)
            {
                if (isRename && IncompleteScope) throw new IOException("이름 변경 전에 장비 워크플로우 전체를 검사하세요.");
                checkInventory?.Invoke();
            }
            edits.Commit(undo);
            Applied = !undo;
        }
        public static async Task<MapRelocation> PreviewAsync(McpServerConnection server,string map,string config,
            string block,string destination,string[] workflows,string? expect,CancellationToken token,bool rename = false)
        {
            string tool = rename ? "tb_map_rename" : "tb_map_impact";
            int i = server.Options.Args.IndexOf("--root");
            if (server.Options.BuiltIn == null || server.Name != BuiltInMcpRegistry.TestBench ||
                server.Options.Url != null || i < 0 || i+1 >= server.Options.Args.Count || !server.IsConnected ||
                !server.Tools.Any(t => t.ReadOnlyHint && t.Name == tool))
                throw new InvalidOperationException("Connect an updated local TestBench MCP server.");
            string root = server.Options.Args[i+1];
            var observed = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            string Include(string path)
            {
                if (!PathUtil.IsUnder(root,path)) throw new IOException("Select files inside the MCP project.");
                observed.Add(path,ReadHash(path));
                return PathUtil.Relative(root,path);
            }
            var args = new JsonObject { ["map"]=Include(map),["settings"]=Include(config),["block"]=block,[rename ? "replacement" : "address"]=destination };
            if (expect != null) args["expect"] = Include(expect);
            var list = new JsonArray();
            foreach (var file in workflows) list.Add(Include(file));
            args["workflows"] = list;
            var response = await server.CallAsync(tool,args,token);
            token.ThrowIfCancellationRequested();
            if (response.IsError) throw new IOException(response.Text);
            var report = JsonNode.Parse(response.Text)!;
            MapRelocation change;
            if(rename)change=new MapRelocation(map,config,root,observed,report,block,destination,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NexaCoder","GraphBackups",Guid.NewGuid().ToString("N")));
            else change=new MapRelocation(map,observed,report,block,Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NexaCoder","GraphBackups",Guid.NewGuid().ToString("N")));
            foreach(var file in workflows.Concat(expect==null?Array.Empty<string>():new[]{expect}))
                change.sources.Add(PathUtil.Relative(root,file),(file,observed[file]));
            change.isRename = rename;
            var scope = report["workflowScope"] as JsonObject;
            if ((bool?)scope?["complete"] == true)
            {
                string? relative = (string?)scope!["directory"];
                string? directory = relative == null ? Path.GetDirectoryName(workflows.FirstOrDefault() ?? "") :
                    Path.GetFullPath(Path.Combine(root,relative));
                if (string.IsNullOrEmpty(directory) || !PathUtil.IsUnder(root,directory!))
                    throw new IOException("장비 폴더를 확인할 수 없습니다. TestBench를 업데이트하세요.");
                var snapshot = workflows.ToArray();
                change.checkInventory = () => CheckInventory(directory!,snapshot);
                change.checkInventory();
            }
            else if (scope != null)
            {
                change.IncompleteScope = true;
                var missing = scope["missing"]!.AsArray();
                if (missing.Count + workflows.Length > 128) throw new IOException("Workflow limit exceeded.");
                change.MissingWorkflows = missing.Select(item =>
                {
                    var relative = item!.GetValue<string>();
                    if (Path.IsPathRooted(relative) || relative.Contains(":") ||
                        !relative.EndsWith(".workflow",StringComparison.OrdinalIgnoreCase) ||
                        relative.Split('/','\\').Any(part => part.Length==0 || part.StartsWith(".")))
                        throw new IOException("Invalid workflow path.");
                    var file = Path.GetFullPath(Path.Combine(root,relative));
                    if (!PathUtil.IsUnder(root,file)) throw new IOException("Workflow outside project.");
                    return file;
                }).ToArray();
            }
            return change;
        }
    }
}
