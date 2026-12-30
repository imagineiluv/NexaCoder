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
    public sealed record ScenarioProgress(string RunId,string State,int? Current,IReadOnlyDictionary<int,string> Results,string Output);

    public static class ScenarioExecution
    {
        public static async Task RunAsync(McpServerConnection server,string path,string savedHash,string mode,string scenario,
            Func<string,bool> approve,Action<ScenarioProgress> show,Func<bool> stop)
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
            string revision = BackupStore.HashBytes(Encoding.UTF8.GetBytes(draft)).ToLowerInvariant();
            string relative = PathUtil.Relative(root,path);
            var profile = JsonNode.Parse(draft)!;
            int count = profile["scenarios"]!.AsArray().Single(s => s!["id"]!.GetValue<string>() == scenario)!["steps"]!.AsArray().Count;
            await ScenarioValidation.CheckAsync(server,draft,CancellationToken.None);
            if (stop() || !approve($"Start one local TCP/simulator run?\n{path}\nMode {mode} • Scenario {scenario}\n" +
                $"Revision {revision}\nOnly isolated loopback services should be listening. Results are written inside the project."))
                throw new OperationCanceledException("Run not started.");
            async Task<JsonObject> Call(string name, JsonObject args)
            {
                if (!server.IsConnected) throw new IOException("Connection lost. Check run state before restarting.");
                var response = await server.CallAsync(name,args,CancellationToken.None);
                if (response.IsError) throw new IOException(response.Text);
                var data = JsonNode.Parse(response.Text)?.AsObject() ?? throw new IOException("Missing run report.");
                if (data["profileRevision"]?.GetValue<string>() != revision || data["scenario"]?.GetValue<string>() != scenario)
                    throw new IOException("Run does not match this scenario revision.");
                return data;
            }
            var start = await Call("tb_run_start",new JsonObject { ["profile"] = relative, ["profileRevision"] = revision,
                ["mode"] = mode, ["scenario"] = scenario, ["confirm"] = true });
            string id = start["runId"]?.GetValue<string>() ?? throw new IOException("Missing run ID.");
            bool cancelled = false;
            while (true)
            {
                bool cancel = !cancelled && stop();
                cancelled |= cancel;
                var report = await Call(cancel ? "tb_run_cancel" : "tb_run_status",new JsonObject { ["runId"] = id });
                if (report["runId"]?.GetValue<string>() != id) throw new IOException("Unexpected run ID.");
                var state = report["state"]?.GetValue<string>() ?? throw new IOException("Missing run state.");
                var current = report["currentStepIndex"]?.GetValue<int>();
                var results = report["steps"]!.AsArray().ToDictionary(s => s!["index"]!.GetValue<int>(),s => s!["result"]!.GetValue<string>());
                if (current < 0 || current >= count || results.Keys.Any(k => k < 0 || k >= count))
                    throw new IOException("Invalid step index.");
                show(new ScenarioProgress(id,state,current,results,report["output"]?.GetValue<string>() ?? ""));
                if (state != "running" && state != "cancelling") return;
                await Task.Delay(200);
            }
        }
    }
}
