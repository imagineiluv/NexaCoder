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
