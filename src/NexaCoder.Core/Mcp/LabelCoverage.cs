using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace NexaCoder.Core.Mcp
{
    public sealed class LabelCoverage
    {
        public sealed record Branch(string Id,string Fault,string Expected,int Remaining,string[] Path);
        public sealed record Attempt(string Id,string RunId,bool Passed,string Actual,int Remaining,string[] Path);
        CoverageJournal? journal;
        readonly List<Attempt> history = new();
        readonly Dictionary<string,DateTime> times = new();
        public DateTime RecordedAt(Attempt attempt) => times[attempt.RunId].ToLocalTime();

        public void Restore(string path,string? root = null)
        {
            if (journal != null || history.Count != 0) throw new InvalidOperationException("Open a fresh plan before restoring.");
            var store = new CoverageJournal(root ?? CoverageJournal.DefaultRoot,path,Profile,
                "labels/v1/" + System.Text.Json.JsonSerializer.Serialize(Cases));
            foreach (var item in store.Read())
            {
                var attempt = Record(Field(item.Data,"id"),item.Data);
                times[attempt.RunId] = item.Time;
            }
            journal = store;
        }
        public IReadOnlyList<Attempt> History => history;
        public IReadOnlyList<Branch> Cases { get; }
        public string Profile { get; }

        static string Field(JsonNode item,string key) =>
            item[key]?.GetValue<string>() is string s && !string.IsNullOrWhiteSpace(s) ? s : throw new InvalidDataException("Missing " + key);
        static string[] PathOf(JsonNode item) => item["path"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

        internal LabelCoverage(string profile,JsonNode plan)
        {
            Profile = profile;
            Cases = plan["cases"]!.AsArray().OfType<JsonObject>().Select(c => new Branch(Field(c,"id"),Field(c,"fault"),
                Field(c,"expected"),c["remaining"]!.GetValue<int>(),PathOf(c))).ToArray();
            if (Cases.Count != 5 || !Cases.Select(c => c.Id).OrderBy(x => x,StringComparer.Ordinal)
                .SequenceEqual(new[]{"misread","no-read","normal","reconnect","timeout"}) ||
                Cases.Any(c => c.Path.Length == 0 || c.Path.Last() != c.Expected))
                throw new InvalidDataException("Incomplete or duplicate label test plan.");
        }

        public Attempt? Latest(string id) => history.LastOrDefault(a => a.Id == id);
        public string[] Pending(bool failuresOnly) => Cases.Where(c => Latest(c.Id)?.Passed == false ||
            (!failuresOnly && Latest(c.Id) == null)).Select(c => c.Id).ToArray();

        internal Attempt Record(string id,JsonNode result)
        {
            var test = Cases.Single(c => c.Id == id);
            string run = Field(result,"runId");
            if (Field(result,"id") != id || history.Any(a => a.RunId == run))
                throw new InvalidDataException("Duplicate or unexpected result.");
            string actual = Field(result,"actual");
            var path = PathOf(result);
            int remaining = result["remaining"]!.GetValue<int>();
            bool passed = result["passed"]!.GetValue<bool>() && actual == test.Expected &&
                remaining == test.Remaining && test.Path.SequenceEqual(path);
            var attempt = new Attempt(id,run,passed,actual,remaining,path);
            times[run] = journal == null ? DateTime.UtcNow : journal.Append(new JsonObject
            {
                ["id"] = id, ["runId"] = run, ["passed"] = passed, ["remaining"] = remaining,
                ["actual"] = actual, ["path"] = result["path"]!.DeepClone()
            });
            history.Add(attempt);
            return attempt;
        }

        static async Task<JsonNode> Call(McpServerConnection server,string tool,JsonObject args,CancellationToken token)
        {
            if (!server.IsConnected || server.Name != BuiltInMcpRegistry.TestBench || server.Options.BuiltIn == null ||
                !server.Tools.Any(t => t.Name == tool && t.ReadOnlyHint == (tool == "tb_label_plan")))
                throw new InvalidOperationException("Connect an updated local TestBench server.");
            var result = await server.CallAsync(tool,args,token);
            token.ThrowIfCancellationRequested();
            if (result.IsError) throw new IOException(result.Text);
            return JsonNode.Parse(result.Text) ?? throw new IOException("Missing TestBench result.");
        }

        public static async Task<LabelCoverage> PlanAsync(McpServerConnection server,string profile,CancellationToken token) =>
            new LabelCoverage(profile,await Call(server,"tb_label_plan",new JsonObject { ["json"] = profile },token));

        public async Task<Attempt> RunAsync(McpServerConnection server,string id,Func<bool> approved,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!Cases.Any(c => c.Id == id) || !server.Options.Args.Contains("--allow-local-run") || !approved())
                throw new InvalidOperationException("Local label simulation not approved.");
            return Record(id,await Call(server,"tb_label_case",new JsonObject
                { ["json"] = Profile, ["caseId"] = id, ["confirm"] = true },token));
        }
    }
}
