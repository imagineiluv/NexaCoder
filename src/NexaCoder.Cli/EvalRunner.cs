using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Tools.CSharp;
using NexaCoder.Tools.Hosting;

namespace NexaCoder.Cli
{
    /// <summary>
    /// Runs evals/tasks/*: copies each task's repo/ folder to a temp directory, runs the agent on the prompt with
    /// edits auto-approved, then checks the result. Use it to compare models, quantizations and settings.
    /// </summary>
    internal static class EvalRunner
    {
        public static async Task<int> RunAsync(CliOptions options)
        {
            var root = CliHost.ResolveRoot(options);
            var tasksDir = Path.GetFullPath(options.Arguments.FirstOrDefault() ?? Path.Combine(root, "evals", "tasks"));
            if (!Directory.Exists(tasksDir)) throw new ArgumentException($"Tasks directory not found: {tasksDir}");

            var config = CliHost.LoadConfig(options, root);
            config.AutoApprove = true;

            var taskDirs = Directory.GetDirectories(tasksDir)
                .Where(d => File.Exists(Path.Combine(d, "task.json")))
                .Where(d => options.Filter is null || Path.GetFileName(d).Contains(options.Filter, StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d, StringComparer.Ordinal)
                .ToList();
            if (taskDirs.Count == 0) throw new ArgumentException($"No tasks (folders with task.json) in {tasksDir}");

            Console.WriteLine($"Model {config.Llm.Model} @ {config.Llm.BaseUrl}, {taskDirs.Count} task(s)\n");
            var results = new JsonArray();
            int passed = 0;
            foreach (var dir in taskDirs)
            {
                var name = Path.GetFileName(dir);
                var task = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "task.json")), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })!.AsObject();
                var work = Path.Combine(Path.GetTempPath(), "nexacoder-eval", $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}");
                CopyDirectory(Path.Combine(dir, "repo"), work);

                var taskConfig = JsonSerializer.Deserialize<NexaConfig>(JsonSerializer.Serialize(config, NexaConfig.JsonOptions), NexaConfig.JsonOptions)!;
                if (task["maxSteps"] is JsonValue ms && ms.TryGetValue<int>(out var maxSteps)) taskConfig.Agent.MaxSteps = maxSteps;
                if (task["verify"] is JsonValue verify && verify.TryGetValue<string>(out var verifyMode)) taskConfig.Build.Verify = verifyMode;

                Console.WriteLine($"== {name}");
                using var app = AppHost.Create(work, taskConfig, prompt: null);
                var sw = Stopwatch.StartNew();
                var run = await app.Agent.RunAsync(task["prompt"]!.ToString(), new EvalObserver(), CancellationToken.None);
                sw.Stop();

                var failures = Check(task["checks"] as JsonArray, work, run.FinalText);
                bool ok = failures.Count == 0 && run.Reason == AgentStopReason.Completed;
                if (ok) passed++;
                Console.ForegroundColor = ok ? ConsoleColor.Green : ConsoleColor.Red;
                Console.WriteLine($"   {(ok ? "PASS" : "FAIL")}  {run.Steps} steps, {sw.Elapsed.TotalSeconds:0}s, stop: {run.Reason}");
                Console.ResetColor();
                foreach (var f in failures) Console.WriteLine("   - " + f);
                Console.WriteLine($"   workdir: {work}");

                results.Add(new JsonObject
                {
                    ["task"] = name,
                    ["pass"] = ok,
                    ["steps"] = run.Steps,
                    ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1),
                    ["stop"] = run.Reason.ToString(),
                    ["promptTokens"] = app.Agent.Session.TotalPromptTokens,
                    ["completionTokens"] = app.Agent.Session.TotalCompletionTokens,
                    ["failures"] = new JsonArray(failures.Select(f => (JsonNode)f).ToArray()),
                    ["workdir"] = work,
                });
            }

            Console.WriteLine($"\n{passed}/{taskDirs.Count} passed");
            var resultsDir = Path.Combine(root, "evals", "results");
            Directory.CreateDirectory(resultsDir);
            var report = new JsonObject
            {
                ["time"] = DateTimeOffset.Now.ToString("O"),
                ["model"] = config.Llm.Model,
                ["baseUrl"] = config.Llm.BaseUrl,
                ["toolMode"] = config.Llm.ToolMode,
                ["contextWindow"] = config.Llm.ContextWindow,
                ["passed"] = passed,
                ["total"] = taskDirs.Count,
                ["tasks"] = results,
            };
            var file = Path.Combine(resultsDir, $"{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.WriteAllText(file, report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Report: {file}");
            return passed == taskDirs.Count ? 0 : 1;
        }

        /// <summary>
        /// Check types: fileContains / fileNotContains (path, value), csharpValid (path), responseContains (value).
        /// </summary>
        internal static List<string> Check(JsonArray? checks, string work, string response)
        {
            var failures = new List<string>();
            if (checks is null) return failures;
            foreach (var node in checks)
            {
                if (node is not JsonObject c) continue;
                var type = c["type"]?.ToString() ?? "";
                var path = c["path"]?.ToString();
                var value = c["value"]?.ToString() ?? "";
                var full = path is null ? null : Path.Combine(work, path);
                string? FileText() => full is not null && File.Exists(full) ? File.ReadAllText(full) : null;

                switch (type)
                {
                    case "fileContains":
                        if (FileText() is not { } a) failures.Add($"{path} is missing");
                        else if (!a.Contains(value, StringComparison.Ordinal)) failures.Add($"{path} does not contain \"{value}\"");
                        break;
                    case "fileNotContains":
                        if (FileText() is { } b && b.Contains(value, StringComparison.Ordinal)) failures.Add($"{path} still contains \"{value}\"");
                        break;
                    case "csharpValid":
                        if (FileText() is not { } cs) failures.Add($"{path} is missing");
                        else if (SyntaxChecker.Errors(cs) is { Count: > 0 } errors) failures.Add($"{path} has syntax errors: {errors[0].Id} {errors[0].Message} (line {errors[0].Line})");
                        break;
                    case "responseContains":
                        if (!response.Contains(value, StringComparison.OrdinalIgnoreCase)) failures.Add($"the answer does not mention \"{value}\"");
                        break;
                    default:
                        failures.Add($"unknown check type '{type}'");
                        break;
                }
            }

            return failures;
        }

        static void CopyDirectory(string source, string destination)
        {
            if (!Directory.Exists(source)) throw new ArgumentException($"Task fixture folder not found: {source}");
            foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            {
                Directory.CreateDirectory(Path.Combine(destination, Compat.GetRelativePath(source, dir)));
            }

            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                File.Copy(file, Path.Combine(destination, Compat.GetRelativePath(source, file)), overwrite: true);
            }
        }

        sealed class EvalObserver : NullAgentObserver
        {
            public override void OnToolCall(NexaCoder.Core.Llm.ToolCall call, string summary) => Console.WriteLine("   > " + summary);

            public override void OnToolResult(NexaCoder.Core.Llm.ToolCall call, NexaCoder.Core.Tools.ToolResult result)
            {
                if (result.IsError) Console.WriteLine("     " + result.Output.Split('\n')[0]);
            }

            public override void OnNotice(string message) => Console.WriteLine("   ! " + message);
        }
    }
}
