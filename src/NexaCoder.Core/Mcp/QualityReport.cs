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
    public sealed class QualityReport
    {
        public sealed record Finding(string Rule,string Severity,string[] Nodes,string Reason)
        {
            internal string Key => JsonSerializer.Serialize(new { Rule,Severity,Nodes,Reason });
        }
        public sealed record Change(Finding Item,string State)
        {
            public override string ToString() => $"{State} • {Item.Severity} • {Item.Rule} • {string.Join(" → ",Item.Nodes)} • {Item.Reason}";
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
            if (!Truncated) foreach (var item in old.Values) yield return new Change(item,"No longer reported");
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

        public static async Task<QualityReport> CheckAsync(McpServerConnection server,string text,CancellationToken token,string? interlocks=null)
        {
            if (!server.IsConnected || server.Name!=BuiltInMcpRegistry.TestBench || server.Options.BuiltIn==null ||
                server.Options.Url!=null || !server.Tools.Any(t=>t.Name=="tb_workflow_quality" && t.ReadOnlyHint))
                throw new InvalidOperationException("Connect an updated local TestBench MCP server.");
            var args = new JsonObject { ["json"]=text };
            if (interlocks!=null) args["interlocks"]=interlocks;
            var response = await server.CallAsync("tb_workflow_quality",args,token);
            token.ThrowIfCancellationRequested();
            if (response.IsError) throw new IOException(response.Text);
            var result = JsonNode.Parse(response.Text)!;
            if (interlocks!=null && (int?)result["interlockCount"]!=JsonNode.Parse(interlocks)!["rules"]!.AsArray().Count)
                throw new InvalidDataException("The server did not confirm all interlock checks.");
            return new QualityReport(result);
        }
    }
}
