using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Mcp
{
    public sealed record SignalChange(WorkflowGraph Draft,string Summary,string[] Tests)
    {
        public sealed record Use(string Mode,string Scenario,int? Index,string Reason,string Kind,string Source)
        {
            public string Category=>Reason switch {
                "interlock"=>"인터록", "possible-reset"=>"리셋 후보", "initial-state"=>"초기 상태",
                "wave"=>"파형", "sig"=>"직접 참조", "see.on" or "see.off" or "see.read"=>"기대 상태",
                _=>"검토 필요"
            };
        }
        public IReadOnlyList<Use> Uses { get; init; }=Array.Empty<Use>();

        static Use[] Resolve(WorkflowGraph graph,JsonArray references)
        {
            var source=JsonNode.Parse(graph.Text)!;
            var scenarios=source["scenarios"]!.AsArray().ToDictionary(s=>(string)s!["id"]!,StringComparer.Ordinal);
            return references.Select(item=>{
                var reference=item!.AsObject();
                string scenario=(string)reference["scenario"]!;
                int? index=(int?)reference["index"];
                if(!scenarios.TryGetValue(scenario,out var plan) || plan?["steps"] is not JsonArray steps ||
                    index<0 || index>=steps.Count)
                    throw new InvalidDataException("Impact reference outside this scenario.");
                string reason=(string)reference["reason"]!;
                string text=index.HasValue?steps[index.Value]!.ToString():
                    (reason=="initial-state"?source["signalsOn"]:plan["wave"])?.ToString()??scenario;
                return new Use((string)reference["mode"]!,scenario,index,reason,(string?)reference["kind"]??"",text);
            }).ToArray();
        }

        internal static SignalChange Preview(WorkflowGraph graph,string tag,JsonNode report)
        {
            if (!graph.Sequence || report["scope"]?.GetValue<string>() != "profile" ||
                report["saved"]?.GetValue<bool>() != false || report["executed"]?.GetValue<bool>() != false ||
                !string.Equals(BackupStore.HashBytes(Encoding.UTF8.GetBytes(graph.Text)),
                    report["profileRevision"]?.GetValue<string>(),StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Stale impact preview. Analyze again.");
            var impact = report["impact"]!.AsObject();
            var before = impact["before"]!.GetValue<string>();
            var after = impact["after"]!.GetValue<string>();
            if (impact["tag"]?.GetValue<string>() != tag || string.IsNullOrWhiteSpace(after) || before == after)
                throw new InvalidDataException("Choose a different address for this signal.");
            if (impact["conflicts"] is not JsonArray conflicts || conflicts.Count > 0)
                throw new InvalidDataException("Address already assigned • " + impact["conflicts"]);
            var draft = graph.ChangeAddress(tag,before,after);
            var text = new StringBuilder();
            text.AppendLine($"{impact["profile"]}  {impact["equipment"]}  →  {tag}    {before} → {after}");
            text.AppendLine("Signal links • " + string.Join(", ",impact["links"]!.AsArray().Select(n => n!.ToString())));
            text.AppendLine("Scope • current profile only. Review external maps and dynamic references separately.");
            text.AppendLine("Revalidate all modes before saving. No device commands are sent.");
            var groups = impact["references"]!.AsArray().Select(r => r!.AsObject()).GroupBy(r =>
                (Mode:r["mode"]!.GetValue<string>(),Scenario:r["scenario"]!.GetValue<string>())).ToList();
            foreach (var group in groups)
            {
                text.AppendLine($"\n{group.Key.Mode} → {group.Key.Scenario}");
                foreach (var use in group)
                {
                    string location = use["index"] is JsonValue i ? $"Step {i.GetValue<int>()+1}" : "Scenario";
                    text.AppendLine($"    {location}   {use["kind"]}   {use["reason"]}");
                }
            }
            if (groups.Count == 0) text.AppendLine("No direct tests found. Review all scenarios.");
            return new SignalChange(draft,text.ToString(),groups.Select(g => g.Key.Scenario).Distinct().ToArray())
                { Uses=Resolve(graph,impact["references"]!.AsArray()) };
        }

        public static async Task<SignalChange> AnalyzeAsync(McpServerConnection server,WorkflowGraph graph,string tag,string address,CancellationToken token)
        {
            const string tool = "tb_signal_impact";
            if (server.Name != BuiltInMcpRegistry.TestBench || server.Options.BuiltIn == null ||
                !server.IsConnected || !server.Tools.Any(t => t.Name == tool && t.ReadOnlyHint))
                throw new InvalidOperationException("Connect an updated local TestBench server.");
            var response = await server.CallAsync(tool,new JsonObject
                { ["json"]=graph.Text,["tag"]=tag,["address"]=address },token);
            token.ThrowIfCancellationRequested();
            if (response.IsError) throw new IOException(response.Text);
            var preview = Preview(graph,tag,JsonNode.Parse(response.Text)!);
            var check = await ScenarioValidation.CheckAsync(server,preview.Draft.Text,token);
            return preview with { Summary = preview.Summary + "\n" + check };
        }
    }
}
