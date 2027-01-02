using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace NexaCoder.Core.Mcp
{
    public sealed class PlcDebugger
    {
        readonly McpServerConnection server;
        readonly string workflow, filename, revision;
        string? session;
        int pause;
        public sealed record Signal(string Key,string Value)
        {
            public override string ToString()=>Key+"  ·  "+Value.Replace("\r"," ").Replace("\n"," ");
        }
        public sealed record Observation(string Key,string Scope,string Value,string? Previous,int Pause,DateTimeOffset Received)
        {
            public bool Changed=>Previous!=null && Previous!=Value;
            public string Marker=>Changed?"Δ":Previous==null?"신규":"";
            public string Time=>Received.ToLocalTime().ToString("HH:mm:ss.fff");
        }

        internal sealed class WatchHistory
        {
            string? session;
            readonly Dictionary<int,(int Run,Dictionary<string,Observation> Values)> frames=new();
            readonly Dictionary<string,Observation> tags=new(StringComparer.OrdinalIgnoreCase);
            public Observation[] Observe(string id,string device,int pause,JsonNode location,Signal[] signals,DateTimeOffset now)
            {
                if (session!=id)
                {
                    frames.Clear();
                    tags.Clear();
                    session=id;
                }
                int depth=(int?)location["depth"]??0,run=(int?)location["run"]??0;
                foreach (var key in frames.Keys.Where(k=>k>depth).ToArray()) frames.Remove(key);
                if (!frames.TryGetValue(depth,out var frame) || frame.Run!=run)
                    frames[depth]=frame=(run,new Dictionary<string,Observation>(StringComparer.OrdinalIgnoreCase));
                string workflow=(string?)location["workflow"]??"";
                var result=new List<Observation>();
                foreach (var signal in signals)
                {
                    bool variable=signal.Key.StartsWith("$",StringComparison.Ordinal);
                    var memory=variable?frame.Values:tags;
                    memory.TryGetValue(signal.Key,out var prior);
                    string? previous=prior!=null && prior.Pause==pause && prior.Value==signal.Value ?
                        prior.Previous : prior?.Value;
                    string scope=variable?workflow+" #"+run:"PLC · "+(string.IsNullOrWhiteSpace(device)?"기본 장치":device);
                    var sample=new Observation(signal.Key,scope,signal.Value,previous,pause,now);
                    memory[signal.Key]=sample;
                    result.Add(sample);
                }
                return result.ToArray();
            }
        }
        readonly WatchHistory history=new();
        public Observation[] Observations { get; private set; }=Array.Empty<Observation>();
        public Signal[] Signals { get; private set; }=Array.Empty<Signal>();
        internal static Signal[] PausedSignals(string state,JsonNode? location)
        {
            if (state!="paused" || location==null) return Array.Empty<Signal>();
            IEnumerable<Signal> Read(string field,string prefix)
            {
                if (location[field] is not JsonObject values) yield break;
                foreach (var pair in values)
                    if (!string.IsNullOrWhiteSpace(pair.Key) && pair.Value is JsonValue value &&
                        value.TryGetValue<string>(out var text))
                        yield return new Signal(prefix+pair.Key,text);
            }
            return Read("variables","$").Concat(Read("tags","")).OrderBy(s=>s.Key,StringComparer.OrdinalIgnoreCase).ToArray();
        }

        public static string[] WatchChoices(IEnumerable<string> nodes)
        {
            var choices=new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in nodes)
            {
                if (JsonNode.Parse(node)?["properties"] is not JsonObject p ||
                    p["tag"] is not JsonValue tag || !tag.TryGetValue<string>(out var block) ||
                    p["item"] is not JsonValue item || !item.TryGetValue<string>(out var name)) continue;
                string key=block+"."+name;
                if (key.Length<=128 && !string.IsNullOrWhiteSpace(block) && !string.IsNullOrWhiteSpace(name) &&
                    key.Count(c=>c=='.')==1 && key.IndexOfAny(new[]{',','{','}','$','\n','\r'})<0)
                    choices.Add(key);
            }
            return choices.ToArray();
        }

        public string State { get; private set; } = "idle";
        public string Current { get; private set; } = "";
        public string Detail { get; private set; } = "";
        public string[] Stack { get; private set; } = Array.Empty<string>();
        public string Root => workflow;
        public string DisplayWorkflow { get; private set; } = "";
        public int? ChildRun { get; private set; }
        public (string Id,string Caption)[] ChildNodes { get; private set; } = Array.Empty<(string,string)>();
        public (string From,string To,string Port,string Caption)[] ChildEdges { get; private set; } = Array.Empty<(string,string,string,string)>();
        public int CurrentDepth { get; private set; }
        JsonObject? displayVisits, displayPorts;
        public int Visit(string id) => (int?)displayVisits?[id] ?? 0;
        public bool Returned(string id,string port) => (bool?)displayPorts?[id]?[port] ?? false;
        public string Failure { get; private set; } = "";
        public string[] ErrorPath { get; private set; } = Array.Empty<string>();
        public int Visits { get; private set; }
        public string[] Recent { get; private set; } = Array.Empty<string>();
        public bool Active => State is "paused" or "running" or "stopping";

        public PlcDebugger(McpServerConnection server,string path,string text,string? hash)
        {
            this.server=server;
            workflow=(string?)JsonNode.Parse(text)?["metadata"]?["id"] ?? throw new InvalidDataException("Workflow metadata.id required.");
            filename=Path.GetFileName(path);
            revision=hash ?? throw new IOException("Reopen the saved workflow.");
        }

        string lastDevice="", lastWatches="";
        string? candidate, expected, replaySession;
        bool matchedInputs;
        string? originalSession;
        public bool TraceMatched { get; private set; } = true;
        int appliedEdits;
        bool confirmed, completed;

        public async Task RetestAsync(string draft,Func<bool> allowed,Action<string> progress,CancellationToken token)
        {
            if (!TraceMatched) throw new InvalidOperationException("Trace did not reproduce the original failure.");
            var fault=JsonNode.Parse(Failure) ?? throw new InvalidOperationException("Missing failure evidence.");
            string at=fault["workflow"]+"/"+fault["node"];
            var trial=new PlcDebugger(server,filename,draft,revision) { candidate=draft,expected=at,replaySession=originalSession ?? session ?? throw new InvalidOperationException("Missing failure session.") };
            if (trial.Root!=Root) throw new InvalidDataException("Workflow ID changed.");
            void Check()
            {
                token.ThrowIfCancellationRequested();
                if (!allowed()) throw new OperationCanceledException("PLC retest stopped.");
            }
            try
            {
                Check();
                await trial.SendAsync("noDebug",lastDevice,"",token,lastWatches);
                while (trial.Active)
                {
                    Check();
                    progress(trial.State+" • "+trial.Current);
                    await Task.Delay(180,token);
                    Check();
                    await trial.SendAsync("status","","",token);
                }
                Check();
                if (!trial.confirmed) throw new InvalidOperationException("Simulator did not confirm the candidate retest.");
                if (trial.State!="Succeeded" || trial.Failure.Length!=0)
                    throw new InvalidOperationException("PLC retest failed. "+trial.Detail+" "+trial.Failure);
                if (!trial.matchedInputs) throw new InvalidOperationException("Replay diverged from the previous node path or random draw sequence. Review the draft manually.");
                if (!trial.completed) throw new InvalidOperationException("Retest skipped the failing node "+at);
                progress("PLC retest passed • "+at+" completed • "+trial.Visits+" visits • "+trial.appliedEdits+" edits replayed");
            }
            finally
            {
                if (trial.Active && server.IsConnected)
                    await trial.SendAsync("stop","","",CancellationToken.None);
            }
        }

        public async Task SendAsync(string action,string device,string points,CancellationToken token,string watches="",string target="",string value="",string destination="",int? traceIndex=null)
        {
            if (!server.IsConnected || server.Options.Url!=null || !server.Tools.Any(t=>t.Name=="emu_debug" && !t.ReadOnlyHint))
                throw new InvalidOperationException("Connect a local NexaEmulator.Console --mcp server.");
            bool runTo=action is "runTo" or "move";
            bool noDebug=action=="noDebug";
            if (runTo && string.IsNullOrWhiteSpace(destination)) throw new InvalidOperationException("Select a node first.");
            if (noDebug || (action=="runTo" && !Active)) action="start";
            bool stepOnEntry = !Active && (action == "into" || action == "over");
            if (stepOnEntry) action = "start";
            var args=new JsonObject { ["action"]=action };
            if (runTo) args["runTo"]=destination;
            if (action=="move") args["confirm"]=true;
            if (noDebug) args["noDebug"]=true;
            if (action=="start")
            {
                if (Active) throw new InvalidOperationException("Debug session already active.");
                args["workflow"]=workflow;
                if (traceIndex!=null)
                {
                    if (!TraceMatched || traceIndex<0 || traceIndex>=ErrorPath.Length)
                        throw new InvalidOperationException("Select a visit from the original failure.");
                    var error=JsonNode.Parse(Failure)!;
                    args["verifyNode"]=error["workflow"]+"/"+error["node"];
                    args["replaySession"]=originalSession ?? session;
                    args["traceIndex"]=traceIndex.Value;
                    device=lastDevice;
                    watches=lastWatches;
                }
                if (candidate!=null)
                {
                    args["candidate"]=candidate;
                    args["replaySession"]=replaySession;
                    args["verifyNode"]=expected;
                }
                args["stopOnEntry"]=stepOnEntry; args["confirm"]=true;
                args["filename"]=filename;
                args["watches"]=watches;
                args["revision"]=revision;
                if (!string.IsNullOrWhiteSpace(device)) args["device"]=device.Trim();
            }
            else
            {
                args["session"]=session ?? throw new InvalidOperationException("Start the simulation first.");
                if (action=="set")
                {
                    if (State!="paused" || !Signals.Any(s=>s.Key==target))
                        throw new InvalidOperationException("현재 일시정지 화면의 변수 또는 감시 태그를 선택하세요.");
                    args["target"]=target;
                    args["value"]=value;
                    args["confirm"]=true;
                }
                if (action is "into" or "over" or "out" or "continue" or "runTo" or "move" or "set")
                {
                    if (State!="paused") throw new InvalidOperationException("Wait for a pause before stepping.");
                    args["pauseId"]=pause;
                }
            }
            if (action is "start" or "breakpoints") args["breakpoints"]=noDebug ? "" : points;
            var response=await server.CallAsync("emu_debug",args,token);
            if (response.IsError) throw new IOException(response.Text);
            var data=JsonNode.Parse(response.Text)!;
            string next=data["session"]!.GetValue<string>();
            if (action!="start" && next!=session) throw new IOException("Debug session changed.");
            if (action=="start") originalSession=traceIndex!=null ? originalSession ?? session : null;
            session=next;
            TraceMatched=originalSession==null || ((string?)data["replaySession"]==originalSession &&
                (bool?)data["reproduced"]==true && (bool?)data["matchedInputs"]==true);
            if (action=="start") { lastDevice=device; lastWatches=watches; }
            confirmed=expected!=null && (string?)data["verifyNode"]==expected;
            completed=(bool?)data["verifiedNode"]==true;
            matchedInputs=replaySession!=null && (string?)data["replaySession"]==replaySession && (bool?)data["matchedInputs"]==true;
            appliedEdits=(int?)data["appliedEdits"] ?? 0;
            State=data["state"]!.GetValue<string>();
            pause=data["pauseId"]!.GetValue<int>();
            Visits=(int?)data["visits"] ?? 0;
            Recent=data["recent"]?.AsArray().Select(n=>n!.GetValue<string>()).ToArray() ?? Array.Empty<string>();
            Failure=data["firstError"]?.ToJsonString() ?? "";
            ErrorPath=data["firstError"]?["recent"]?.AsArray().Select(v=>v!.GetValue<string>()).ToArray() ?? Array.Empty<string>();
            var at=data["location"];
            Signals=PausedSignals(State,at);
            Observations=State=="paused" && at!=null ? history.Observe(next,lastDevice,pause,at,Signals,DateTimeOffset.Now) :
                Array.Empty<Observation>();
            CurrentDepth=(int?)at?["depth"] ?? 0;
            var child=data["child"];
            DisplayWorkflow=(string?)child?["workflow"] ?? workflow;
            int? run=(int?)child?["run"];
            if (ChildRun!=run && child!=null)
            {
                ChildNodes=child["nodes"]!.AsArray().Select(n=>(n!["id"]!.GetValue<string>(),n["type"]!.GetValue<string>())).ToArray();
                ChildEdges=child["edges"]!.AsArray().Select(e=>(e!["from"]!.GetValue<string>(),e["to"]!.GetValue<string>(),
                    e["port"]!.GetValue<string>(),e["port"]!.GetValue<string>())).ToArray();
            }
            ChildRun=run;
            displayVisits=(child?["visits"] ?? data["rootVisits"]) as JsonObject;
            displayPorts=(child?["ports"] ?? data["rootPorts"]) as JsonObject;
            Current=at==null ? "" : $"{at["workflow"]}/{at["node"]}";
            Stack=at?["stack"]?.AsArray().Select(n=>n!.GetValue<string>()).ToArray() ?? Array.Empty<string>();
            string mode=(bool?)data["noDebug"]==true ? "Without debugging\n" :
                data["runTo"]!=null ? (Active?"Running to ":"Not reached ")+data["runTo"]+"\n" : "";
            Detail=mode+$"{State}   {Current}   {at?["reason"]}\n{data["fault"]}\nVariables\n{at?["variables"]}\nPLC tags\n{at?["tags"]}";
        }
    }
}
