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
    public sealed record ScenarioProgress(string RunId,string State,int? Current,IReadOnlyDictionary<int,string> Results,string Output)
    {
        public string? Evidence { get; init; }
        public int[]? Visible { get; init; }
        public bool Modified { get; init; }
        public int? FailedIndex { get; init; }
    }

    public sealed record DebugTarget(string Name,string Type,int Version,int PauseId,decimal Value)
    {
        public override string ToString() => $"{Name} = {Value} ({Type})";
    }

    public sealed class ScenarioDebugger
    {
        public HashSet<string> DataPoints { get; } = new();
        public string[] WatchNames { get; private set; } = Array.Empty<string>();
        public static bool ValidWatch(string name) => name.Length > 4 && name.Length <= 68 &&
            (name.StartsWith("tag.",StringComparison.Ordinal) || name.StartsWith("var.",StringComparison.Ordinal)) &&
            name.Skip(4).All(c => char.IsLetterOrDigit(c) || c == '_' || c == '.') &&
            !new[]{"password","secret","credential","token","authorization","key","pin","passwd","비밀번호","암호"}
                .Any(word => name.IndexOf(word,StringComparison.OrdinalIgnoreCase) >= 0);
        public HashSet<int> Breakpoints { get; } = new();
        public Dictionary<int,string> Conditions { get; } = new();
        public IReadOnlyList<DebugTarget> Writable { get; private set; } = Array.Empty<DebugTarget>();
        internal JsonObject? Write { get; private set; }

        public bool SetValue(DebugTarget target,int value)
        {
            if (pending != null || !Writable.Contains(target) || target.PauseId != PauseId || value < 0 ||
                (target.Type == "bool" ? value > 1 : !target.Type.StartsWith("uint",StringComparison.Ordinal) ||
                    !int.TryParse(target.Type.Substring(4),out int width) || value.ToString().Length > width)) return false;
            Write = new JsonObject { ["target"] = target.Name, ["version"] = target.Version, ["pauseId"] = target.PauseId,
                ["value"] = value, ["requestId"] = Guid.NewGuid().ToString("N"), ["confirm"] = true };
            pending = "write";
            Problem = null;
            return true;
        }

        internal JsonObject? TraceWatch { get; private set; }
        internal void DiscardTraceStep()
        {
            if (pending == "step") pending = null;
        }
        public string WatchText { get; private set; } = "";
        public int PauseId { get; private set; }
        string? pending;
        bool changed;
        internal int Target { get; private set; }
        public string? Problem { get; internal set; }

        public void ReplaceBreakpoints(IEnumerable<int> indices, IReadOnlyDictionary<int,string>? conditions = null,IEnumerable<string>? data = null)
        {
            var replacement = indices.ToArray();
            if (data != null)
            {
                var names = data.Distinct().ToArray();
                if (names.Length > 16 || names.Any(n => !ValidWatch(n))) throw new ArgumentException("Invalid data breakpoint.");
                DataPoints.Clear();
                DataPoints.UnionWith(names);
            }
            Breakpoints.Clear();
            Breakpoints.UnionWith(replacement);
            Conditions.Clear();
            if (conditions != null)
                foreach (var pair in conditions)
                    if (Breakpoints.Contains(pair.Key)) Conditions[pair.Key] = pair.Value;
            changed = true;
            Problem = null;
        }

        public int? MovedTo { get; private set; }
        public HashSet<int>? TraversedAfterMove { get; private set; }
        public bool CleanupComplete { get; private set; }
        public bool MoveTo(int index) => SelectTarget(index,"move");
        public bool RunTo(int index) => SelectTarget(index,"runTo");

        private bool SelectTarget(int index,string command)
        {
            if (index < 0 || pending != null || PauseId == 0) return false;
            Target = index;
            pending = command;
            Problem = null;
            return true;
        }

        internal JsonArray Points()
        {
            var points = new JsonArray();
            foreach (int index in Breakpoints.OrderBy(i => i)) points.Add(index.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                (Conditions.TryGetValue(index,out string? condition) ? ":" + condition : ""));
            foreach (var name in DataPoints.OrderBy(n => n)) points.Add("change:" + name);
            return points;
        }

        internal void Reject(string error)
        {
            pending = null;
            Problem = error;
        }

        internal void Observe(JsonObject report)
        {
            static string Values(JsonNode? node) => node is JsonObject map
                ? string.Join("\n",map.Select(kv => kv.Key + " = " + kv.Value)) : "—";
            var writable = new List<DebugTarget>();
            if (report["pendingEdit"] == null && report["writable"] is JsonObject types)
                foreach (var pair in types)
                    if (report["watch"]?[pair.Key] is JsonValue current && report["versions"]?[pair.Key] is JsonValue version)
                        writable.Add(new DebugTarget(pair.Key,pair.Value!.GetValue<string>(),version.GetValue<int>(),PauseId,current.GetValue<decimal>()));
            Writable = writable;
            CleanupComplete = report["cleanupComplete"]?.GetValue<bool>() == true;
            WatchNames = (report["watch"] as JsonObject)?.Select(p => p.Key).Where(ValidWatch).ToArray() ?? Array.Empty<string>();
            TraceWatch = null;
            if (PauseId > 0 && report["watch"] is JsonObject values)
            {
                TraceWatch = new JsonObject();
                foreach (var entry in values.Take(128))
                    if (entry.Value is JsonValue number && number.TryGetValue<decimal>(out _))
                        TraceWatch[entry.Key] = number.DeepClone();
            }
            WatchText = "LIVE WATCH\n" + Values(report["watch"]);
            if (DataPoints.Count > 0) WatchText += "\nWatching changes • " + string.Join(", ",DataPoints.OrderBy(n => n));
            if (report["dataHits"] is JsonArray hits && hits.Count > 0)
            {
                string reason = "DATA BREAKPOINT";
                foreach (var hit in hits.OfType<JsonObject>())
                    reason += $"\n{hit["target"]}  {hit["before"]} → {hit["after"]} • {hit["origin"]}";
                WatchText = reason + "\n\n" + WatchText;
            }
            if (report["changes"] is JsonArray changes && changes.Count > 0)
            {
                WatchText += "\n\nRECENT VALUE CHANGES";
                foreach (var entry in changes.Skip(Math.Max(0,changes.Count-12)).OfType<JsonObject>())
                {
                    string where = entry["index"] is JsonValue index ? "Step " + (index.GetValue<int>()+1) : "Setup";
                    string origin = entry["origin"]?.GetValue<string>() ?? "unknown";
                    if (origin == "observed") origin = "observed • writer unknown";
                    WatchText += $"\n{where} • {origin} • {entry["target"]}  {entry["before"]?.ToString() ?? "—"} → {entry["after"]?.ToString() ?? "—"}";
                }
            }
            if (report["moves"]?.GetValue<int>() > 0 && report["history"] is JsonArray history)
            {
                TraversedAfterMove = new HashSet<int>();
                int? prior = null;
                foreach (var entry in history)
                {
                    int index = entry!["index"]!.GetValue<int>();
                    if (entry["kind"]?.GetValue<string>() == "move")
                    {
                        MovedTo = index;
                        prior = null;
                    }
                    else
                    {
                        if (prior == index - 1) TraversedAfterMove.Add(index - 1);
                        prior = index;
                        MovedTo = null;
                    }
                }
                if (prior is int last && report["currentStepIndex"]?.GetValue<int>() == last + 1)
                    TraversedAfterMove.Add(last);
                WatchText += "\n\nDEBUG PATH • modified run";
                foreach (var item in history.Skip(Math.Max(0,history.Count-12)))
                {
                    int target = item!["index"]!.GetValue<int>() + 1;
                    WatchText += item["kind"]?.GetValue<string>() == "move"
                        ? $"\n#{item["sequence"]}  Move {item["from"]!.GetValue<int>()+1} → {target}"
                        : $"\n#{item["sequence"]}  Step {target} • {item["result"]}";
                }
            }
            if (report["unappliedEdit"] != null) WatchText += "\nRun ended before queued change could be applied.";
            if (report["pendingEdit"] != null) WatchText += "\nChange queued for next boundary";
            if (report["lastEdit"] is JsonObject edit)
                WatchText += $"\nChange #{edit["sequence"]}  {edit["target"]}  {edit["before"]} → {edit["after"]}  applied={edit["applied"]}";
            if (report["evaluation"] is JsonObject evaluation)
            {
                int step = evaluation["index"]!.GetValue<int>() + 1;
                WatchText += $"\n\nLAST CHECK #{evaluation["sequence"]}  •  Step {step}\n" +
                    evaluation["condition"] + "\n" + (evaluation["error"] ?? evaluation["hit"]) +
                    "\nAt evaluation\n" + Values(evaluation["snapshot"]);
            }
        }

        internal void Reconcile(JsonArray points, JsonObject? conditions,JsonArray? data = null)
        {
            if (changed) return;
            DataPoints.Clear();
            if (data != null) foreach (var point in data) DataPoints.Add(point!.GetValue<string>());
            Breakpoints.Clear();
            Conditions.Clear();
            foreach (var point in points)
            {
                int index = point!.GetValue<int>();
                Breakpoints.Add(index);
                if (conditions?[index.ToString(System.Globalization.CultureInfo.InvariantCulture)] is JsonValue value)
                    Conditions[index] = value.GetValue<string>();
            }
        }

        public bool Request(string action)
        {
            if (pending != null || (action == "pause" ? PauseId != 0 :
                (action != "step" && action != "continue") || PauseId == 0)) return false;
            Problem = null;
            pending = action;
            return true;
        }

        internal string? Take()
        {
            if (changed) { changed = false; return "breakpoints"; }
            var action = pending;
            pending = null;
            return action;
        }

        internal void Update(int id)
        {
            if (id != PauseId)
            {
                if (pending == "write") Problem = "Change not sent. Pause state changed.";
                pending = null;
            }
            PauseId = id;
        }
    }

    public static class ScenarioExecution
    {
        public static async Task<(bool Eligible,string Report)> InspectDevicesAsync(McpServerConnection server,string draft,string mode,string scenario)
        {
            var response=await server.CallAsync("tb_validate_draft",new JsonObject
                { ["json"]=draft,["mode"]=mode,["scenario"]=scenario },CancellationToken.None);
            if (response.IsError) throw new IOException(response.Text);
            var data=JsonNode.Parse(response.Text)!.AsObject();
            string revision=BackupStore.HashBytes(Encoding.UTF8.GetBytes(draft)).ToLowerInvariant();
            return DeviceReport(data,revision,mode,scenario);
        }

        internal static (bool Eligible,string Report) DeviceReport(JsonObject data,string revision,string mode,string scenario)
        {
            if ((bool?)data["workflowValid"]!=true || (bool?)data["valid"]!=true)
                throw new InvalidDataException(data["problems"]?.ToJsonString() ?? "Validate the scenario first.");
            if ((string?)data["profileRevision"]!=revision || (string?)data["mode"]!=mode || (string?)data["scenario"]!=scenario ||
                (bool?)data["saved"]!=false || (bool?)data["executed"]!=false)
                throw new InvalidDataException("The device report does not match the selected draft.");
            var issues=data["blockers"]!.AsArray().Select(x=>(string)x!).ToList();
            var lines=new List<string> {mode+" • "+scenario};
            if (data["devices"] is JsonObject plan && data["links"] is JsonArray links)
            {
                issues.AddRange(plan["conflicts"]!.AsArray().Select(x=>(string)x!));
                foreach (var link in links)
                    lines.Add($"{link!["id"]}  {link["protocol"]}  {link["role"]}  {((bool)link["localOnly"]!?"loopback":"external")}  {link["port"]}");
                string Order(string key)=>string.Join(" → ",plan[key]!.AsArray().Select(x=>(string)x!));
                if ((string?)plan["startPolicy"]=="step-driven") lines.Add("단계별 연결 • 각 단계의 연결 조건 확인");
                else
                {
                    lines.Add("시작 순서  "+Order("startOrder"));
                    lines.Add("준비 조건  "+((string?)plan["readyWhen"]=="all-connected"?"모든 장치 연결":(string?)plan["readyWhen"]));
                    lines.Add("종료 순서  "+Order("disconnectOrder"));
                }
            }
            else lines.Add("Update TestBench to see device order and port conflicts.");
            bool eligible=(bool?)data["localRunEligible"]==true && issues.Count==0;
            lines.Insert(0,eligible?"구성 검사 통과 • 실제 포트 점유 상태는 실행 시 확인":"로컬 실행 차단");
            lines.InsertRange(1,issues.Distinct());
            return (eligible,string.Join("\n",lines));
        }

        internal static string[] RegressionOrder(string json,string mode,string scenario)
        {
            var cases = JsonNode.Parse(json)!["scenarios"]!.AsArray()
                .Where(s => s!["modes"] == null || s["modes"]!.AsArray().Any(m => m!.GetValue<string>() == mode))
                .Select(s => s!["id"]!.GetValue<string>()).ToArray();
            if (!cases.Contains(scenario) || cases.Length > 128 || cases.Distinct().Count() != cases.Length)
                throw new InvalidDataException("Invalid regression scenario set.");
            return new[] {scenario}.Concat(cases.Where(s => s != scenario)).ToArray();
        }

        public static async Task VerifyCandidateAsync(McpServerConnection server,string path,string savedHash,string mode,
            string scenario,string priorOutput,string candidate,Func<string,bool> approve,Action<string,ScenarioProgress> show,Func<bool> stop,Func<bool>? inspect=null)
        {
            if (string.IsNullOrWhiteSpace(priorOutput) || new[]{"tb_run_retest","tb_run_start"}.Any(name =>
                !server.Tools.Any(t => t.Name == name && t.InputSchema["properties"]?["candidateJson"] != null)))
                throw new InvalidOperationException("Update TestBench and select a failed run with a result record.");
            foreach (var id in RegressionOrder(candidate,mode,scenario))
            {
                if (stop()) throw new OperationCanceledException("Verification stopped.");
                ScenarioProgress? final = null;
                await RunCoreAsync(server,path,savedHash,mode,id,approve,p => { final = p; show(id,p); },
                    stop,null,candidate,id == scenario ? priorOutput : null,inspect);
                if (final?.State != "pass") throw new InvalidOperationException($"Verification stopped at {id} • {final?.State}");
            }
        }


        public static Task RunAsync(McpServerConnection server,string path,string savedHash,string mode,string scenario,
            Func<string,bool> approve,Action<ScenarioProgress> show,Func<bool> stop, ScenarioDebugger? debug = null,Func<bool>? inspect=null) =>
            RunCoreAsync(server,path,savedHash,mode,scenario,approve,show,stop,debug,null,null,inspect);

        private static async Task RunCoreAsync(McpServerConnection server,string path,string savedHash,string mode,string scenario,
            Func<string,bool> approve,Action<ScenarioProgress> show,Func<bool> stop,ScenarioDebugger? debug,string? candidate,string? prior,Func<bool>? inspect)
        {
            if (server.Options.BuiltIn == null || server.Name != BuiltInMcpRegistry.TestBench ||
                !server.IsConnected || !server.Options.Args.Contains("--allow-local-run") ||
                !server.Tools.Any(t => t.Name == "tb_run_start" && t.InputSchema["properties"]?["profileRevision"] != null) ||
                !server.Tools.Any(t => t.Name == "tb_run_status" && t.ReadOnlyHint) || !server.Tools.Any(t => t.Name == "tb_run_cancel"))
                throw new InvalidOperationException("Enable local runs and connect a revision-aware TestBench MCP server.");
            int rootIndex = server.Options.Args.IndexOf("--root");
            if (rootIndex < 0 || rootIndex+1 >= server.Options.Args.Count) throw new InvalidOperationException("Missing project root.");
            string root = server.Options.Args[rootIndex+1];
            if (!PathUtil.IsUnder(root,path) || !PathUtil.IsSafePath(path)) throw new IOException("Open a profile inside the MCP project.");
            byte[] bytes = File.ReadAllBytes(path);
            if (BackupStore.HashBytes(bytes) != savedHash) throw new IOException("Profile changed. Reopen before running.");
            string draft = new UTF8Encoding(false,true).GetString(bytes);
            if (draft.StartsWith("\uFEFF",StringComparison.Ordinal)) draft = draft.Substring(1);
            string sourceRevision = BackupStore.HashBytes(Encoding.UTF8.GetBytes(draft)).ToLowerInvariant();
            draft = candidate ?? draft;
            string revision = BackupStore.HashBytes(Encoding.UTF8.GetBytes(draft)).ToLowerInvariant();
            string relative = PathUtil.Relative(root,path);
            var profile = JsonNode.Parse(draft)!;
            int count = profile["scenarios"]!.AsArray().Single(s => s!["id"]!.GetValue<string>() == scenario)!["steps"]!.AsArray().Count;
            await ScenarioValidation.CheckAsync(server,draft,CancellationToken.None);
            string confirmation = candidate == null ? "" :
                (prior != null ? "Retest failed run " + prior : "Regression test") +
                "\nConfirm that you reset the isolated simulator for this case. The draft will run without replacing the original.\n";
            if (!stop() && inspect?.Invoke()==true)
            {
                var result=await InspectDevicesAsync(server,draft,mode,scenario);
                if (!result.Eligible) throw new InvalidOperationException(result.Report);
                confirmation+=result.Report.Length<=900 ? result.Report+"\n\n" : result.Report.Substring(0,880)+"… (Device plan)\n\n";
            }
            if (stop() || !approve(confirmation + $"Start one local TCP/simulator run?\n{path}\nMode {mode} • Scenario {scenario}\n" +
                $"Revision {revision}\nOnly isolated loopback services should be listening. Results are written inside the project."))
                throw new OperationCanceledException("Run not started.");
            async Task<JsonObject> Call(string name, JsonObject args)
            {
                if (!server.IsConnected) throw new IOException("Connection lost. Check run state before restarting.");
                var response = await server.CallAsync(name,args,CancellationToken.None);
                if (response.IsError && name is "tb_debug_control" or "tb_debug_write")
                {
                    debug!.Reject(response.Text);
                    response = await server.CallAsync("tb_run_status",new JsonObject { ["runId"] = args["runId"]!.GetValue<string>() },CancellationToken.None);
                }
                if (response.IsError) throw new IOException(response.Text);
                var data = JsonNode.Parse(response.Text)?.AsObject() ?? throw new IOException("Missing run report.");
                if (data["profileRevision"]?.GetValue<string>() != revision || data["scenario"]?.GetValue<string>() != scenario)
                    throw new IOException("Run does not match this scenario revision.");
                return data;
            }
            if (debug != null && !server.Tools.Any(t => t.Name == "tb_debug_control" && t.InputSchema["properties"]?["targetIndex"] != null))
                throw new InvalidOperationException("Update TestBench to enable step debugging.");
            var args = new JsonObject { ["profile"] = relative, ["profileRevision"] = revision,
                ["mode"] = mode, ["scenario"] = scenario, ["confirm"] = true };
            if (debug != null)
            {
                args["breakpoints"] = debug.Points();
                args["timeoutSeconds"] = 300;
            }
            if (candidate != null)
            {
                args["sourceRevision"] = sourceRevision;
                args["candidateJson"] = candidate;
                args["resetConfirmed"] = true;
                if (prior != null) args["priorResult"] = prior;
            }
            if (stop()) throw new OperationCanceledException("Run not started.");
            var start = await Call(prior == null ? "tb_run_start" : "tb_run_retest",args);
            string id = start["runId"]?.GetValue<string>() ?? throw new IOException("Missing run ID.");
            bool cancelled = false;
            while (true)
            {
                bool cancel = !cancelled && stop();
                cancelled |= cancel;
                var request = new JsonObject { ["runId"] = id };
                var action = cancelled ? null : debug?.Take();
                if (action == "write")
                {
                    request = debug!.Write!;
                    request["runId"] = id;
                    request["profileRevision"] = revision;
                }
                else if (action != null)
                {
                    request["action"] = action;
                    if (action == "breakpoints") request["breakpoints"] = debug!.Points();
                    else if (action != "pause") request["pauseId"] = debug!.PauseId;
                    if (action is "runTo" or "move") request["targetIndex"] = debug!.Target;
                    if (action == "move") request["profileRevision"] = revision;
                }
                var report = await Call(cancel ? "tb_run_cancel" : action == "write" ? "tb_debug_write" : action != null ? "tb_debug_control" : "tb_run_status",request);
                if (report["runId"]?.GetValue<string>() != id) throw new IOException("Unexpected run ID.");
                var state = report["state"]?.GetValue<string>() ?? throw new IOException("Missing run state.");
                var current = report["currentStepIndex"]?.GetValue<int>();
                var results = report["steps"]!.AsArray().ToDictionary(s => s!["index"]!.GetValue<int>(),s => s!["result"]!.GetValue<string>());
                if (current < 0 || current >= count || results.Keys.Any(k => k < 0 || k >= count))
                    throw new IOException("Invalid step index.");
                bool paused = report["paused"]?.GetValue<bool>() == true;
                if (report["breakpoints"] is JsonArray activePoints) debug?.Reconcile(activePoints,report["conditions"] as JsonObject,report["dataPoints"] as JsonArray);

                debug?.Update(paused ? report["pauseId"]!.GetValue<int>() : 0);
                debug?.Observe(report);
                var failed = state == "fail" ? report["failure"]?["index"]?.GetValue<int>() : null;
                if (failed is int position && (!results.TryGetValue(position,out var outcome) || outcome != "Fail"))
                    failed = null;
                var visible = report["coveragePlan"]?["indices"]?.AsArray().Select(n => n!.GetValue<int>()).ToArray();
                if (visible != null && (visible.Distinct().Count() != visible.Length || visible.Any(i => i < 0 || i >= count)))
                    throw new IOException("Invalid coverage plan.");
                show(new ScenarioProgress(id,paused ? "paused" : state,current,results,report["output"]?.GetValue<string>() ?? "")
                {
                    Visible = visible, Modified = report["coveragePlan"]?["modified"]?.GetValue<bool>() ?? true,
                    FailedIndex = failed,
                    Evidence = failed == null ? null : System.Text.Json.JsonSerializer.Serialize(new
                    {
                        runId = id, mode, scenario, failure = report["failure"], history = report["history"], changes = report["changes"],
                        results = report["steps"], moves = report["moves"]
                    })
                });
                if (state != "running" && state != "cancelling" &&
                    !((state == "cancelled" || candidate != null) && report["cleanupComplete"]?.GetValue<bool>() == false)) return;
                await Task.Delay(200);
            }
        }
    }
}
