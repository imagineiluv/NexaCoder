using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Agent.Subagents;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.Hosting;

namespace NexaCoder.Cli
{
    /// <summary>
    /// "nexacoder eval": runs the agent on every task of evals/tasks in a fresh copy of the task's repository, with
    /// edits auto-approved, grades the result (changed files, build, hidden tests, mutants) and prints a score from
    /// 0 to 100: the mean pass rate over the tasks. Use it to compare models, quantizations and settings.
    /// </summary>
    internal static class EvalRunner
    {
        /// <summary>Exit code when the server took no more requests: the report has the runs that ended before.</summary>
        internal const int StoppedEarly = 3;

        /// <summary>Why no more runs start; shared by the runs of one eval.</summary>
        internal sealed class EvalStop
        {
            volatile string? _reason;

            public string? Reason => _reason;

            public void Set(string reason) => _reason ??= reason;
        }

        public static async Task<int> RunAsync(CliOptions options)
        {
            if (options.Compare) return EvalCompare.Run(options);
            var root = CliHost.ResolveRoot(options);
            var tasksDir = FindTasksDir(options, root);
            var tasks = EvalTask.LoadAll(tasksDir, options.Filter);
            if (tasks.Count == 0) throw new ArgumentException($"No tasks (folders with task.json) in {tasksDir}" + (options.Filter is null ? "" : $" matching '{options.Filter}'"));

            var config = CliHost.LoadConfig(options, root);
            if (config.RequireOsIsolation) { Console.Error.WriteLine(NexaCoder.Core.Permissions.PermissionEngine.IsolationUnavailableReason); return 1; }
            config.AutoApprove = true;

            // A task is about its own folder: the solution of a task, or another task, must not be found beside it.
            config.DefaultPermissions[PermissionEngine.ExternalReadAction] = PermissionEffect.Ask;
            if (options.GoalRounds > 0) config.Agent.Goal.MaxRounds = options.GoalRounds;
            if (options.Attempts > 0) config.Agent.Goal.Attempts = options.Attempts;
            bool asGoals = options.GoalRounds > 0 || options.Attempts > 1;
            if (options.Examples is { } examples)
            {
                config.Agent.ExamplesFolder = Path.GetFullPath(examples);
                if (!Directory.Exists(config.Agent.ExamplesFolder)) throw new ArgumentException($"--examples: there is no folder {config.Agent.ExamplesFolder}.");
                config.Agent.SimilarExample = true;
            }

            if (options.CheckTasks) return await CheckTasksAsync(tasks, config.Build);

            Console.WriteLine($"Model {config.Llm.Model} @ {config.Llm.BaseUrl}");
            Console.WriteLine($"Tasks {tasks.Count} from {tasksDir}" + (options.Repeat > 1 ? $", {options.Repeat} runs each" : "") + (options.Jobs > 1 ? $", {options.Jobs} at a time" : "") + (asGoals ? $", as goals of up to {config.Agent.Goal.MaxRounds} rounds" + (config.Agent.Goal.Attempts > 1 ? $" and {config.Agent.Goal.Attempts} attempts" : "") : "") + "\n");
            if (!await PreflightAsync(config, tasks)) return 2;

            var stop = new EvalStop();
            var runs = await EvalJobs.RunAsync(
                tasks.SelectMany(task => Enumerable.Range(1, options.Repeat).Select(i => (Func<Task<RunResult?>>)(() => RunOnceAsync(task, config, i, options.Repeat, options.Jobs > 1, asGoals, ResultsDir(tasksDir), stop)))).ToList(),
                options.Jobs);
            var results = Collect(tasks.Select(t => new TaskResult(t)), runs, options.Repeat);
            int missing = runs.Count(r => r is null);
            if (stop.Reason is { } reason)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("Stopped early: the server takes no more requests. " + reason);
                Console.ResetColor();
                Console.WriteLine($"  {runs.Length - missing} of {runs.Length} runs ended before that and count. The others are left out: they say nothing about the model.\n");
                if (results.Count == 0) return StoppedEarly;
            }
            else if (missing > 0)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"{missing} of {runs.Length} runs are left out: the server did not answer, also not in a second try.\n");
                Console.ResetColor();
                if (results.Count == 0) return StoppedEarly;
            }

            var (score, categories) = Score(results);
            PrintSummary(results, score, categories);
            WriteReport(tasksDir, BuildReport(config, options.Repeat, results, score, categories, options.Jobs, asGoals ? config.Agent.Goal.MaxRounds : 0, stop.Reason, missing));
            return stop.Reason is not null ? StoppedEarly : results.All(r => r.Passed == r.Runs.Count) ? 0 : 1;
        }

        /// <summary>The runs by task, in the order they were started. A run that was cut off (null) does not count, nor a task without any.</summary>
        internal static List<TaskResult> Collect(IEnumerable<TaskResult> tasks, IReadOnlyList<RunResult?> runs, int repeat) =>
            tasks.Select((task, t) =>
            {
                task.Runs.AddRange(runs.Skip(t * repeat).Take(repeat).OfType<RunResult>());
                return task;
            }).Where(t => t.Runs.Count > 0).ToList();

        /// <summary>The tasks folder: the argument, else evals/tasks in the repository, else evals/tasks next to nexacoder.exe.</summary>
        static string FindTasksDir(CliOptions options, string root)
        {
            if (options.Arguments.FirstOrDefault() is { } given)
            {
                var full = Path.GetFullPath(given);
                return Directory.Exists(full) ? full : throw new ArgumentException($"Tasks directory not found: {full}");
            }

            var candidates = new[]
            {
                Path.Combine(root, "evals", "tasks"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "evals", "tasks"),
            };
            return candidates.FirstOrDefault(Directory.Exists)
                   ?? throw new ArgumentException("No evaluation tasks found. Looked in:\n  " + string.Join("\n  ", candidates));
        }

        /// <summary>One run; null when the server took no more requests, before it or during it, or did not answer in two tries.</summary>
        static async Task<RunResult?> RunOnceAsync(EvalTask task, NexaConfig config, int run, int repeat, bool parallel, bool asGoal, string resultsDir, EvalStop stop)
        {
            if (stop.Reason is not null) return null;
            var output = new EvalOutput(hold: parallel);
            try
            {
                return await ValidRunAsync(() => RunOnceAsync(task, config, run, repeat, output, asGoal, resultsDir, stop), output.Line);
            }
            finally
            {
                output.Flush();
            }
        }

        /// <summary>A run that the server cut off says nothing about the model: it is made once more, and left out when that is cut off as well.</summary>
        internal static async Task<RunResult?> ValidRunAsync(Func<Task<RunResult?>> run, Action<string> report)
        {
            var result = await run();
            if (result is not { ServerFailed: true }) return result;
            report("   Running it again.\n");
            result = await run();
            if (result is not { ServerFailed: true }) return result;
            report("   The server failed again: this run is left out.\n");
            return null;
        }

        static async Task<RunResult?> RunOnceAsync(EvalTask task, NexaConfig config, int run, int repeat, EvalOutput output, bool asGoal, string resultsDir, EvalStop stop)
        {
            GoalState? goal = null;
            var work = NewWorkDir(task.Name + (repeat > 1 ? $"-{run}" : ""));
            task.Prepare(work);
            var before = EvalGrader.Snapshot(work);

            var taskConfig = JsonSerializer.Deserialize<NexaConfig>(JsonSerializer.Serialize(config, NexaConfig.JsonOptions), NexaConfig.JsonOptions)!;
            taskConfig.Llm = config.Llm.Clone(); // keeps which sampling values were set and which follow the model
            taskConfig.Llm.Seed += run - 1; // the runs of a task are to differ, and the same ones to come again
            if (task.MaxSteps is int maxSteps) taskConfig.Agent.MaxSteps = maxSteps;
            if (task.Verify is { } verify) taskConfig.Build.Verify = verify;
            taskConfig.Agent.Memory = false; // every run starts from the same copy: nothing should carry over

            output.Line($"== {task.Name}" + (repeat > 1 ? $" ({run}/{repeat})" : "") + $"  [{task.Category}]");
            using var clock = new EvalClock(TimeSpan.FromMinutes(task.TimeoutMinutes));
            var observer = new EvalObserver(output, clock);
            var sw = Stopwatch.StartNew();
            AgentRunResult agent;
            long promptTokens, completionTokens;
            long? cachedTokens;
            long subagentTokens;
            JsonObject? route;
            IReadOnlyList<KeyValuePair<string, int>> counters;
            using (var app = AppHost.Create(work, taskConfig, prompt: null))
            {
                if (asGoal && task.GoalChecks.Count > 0)
                {
                    var runner = new GoalRunner(app.Agent, taskConfig.Agent.Goal);
                    goal = await runner.StartAsync(new GoalSpec(task.Prompt, task.GoalChecks.Select(GoalChecks.Parse)), observer, clock.Token);
                    var last = runner.LastRun ?? new AgentRunResult("", 0, AgentStopReason.Cancelled);
                    agent = last with { Steps = goal.Rounds.Sum(r => r.Steps) };
                }
                else
                {
                    agent = await app.Agent.RunAsync(Program.PreparePrompt(app.ClipboardTables, task.Prompt), observer, clock.Token);
                }

                promptTokens = app.Agent.Session.TotalPromptTokens;
                completionTokens = app.Agent.Session.TotalCompletionTokens;
                cachedTokens = app.Agent.Session.TotalCachedPromptTokens;
                subagentTokens = app.Agent.Session.SubagentTokens;
                route = DescribeRoute(app.Agent);
                counters = app.Context.Stats.Snapshot();
            }

            var agentSeconds = sw.Elapsed.TotalSeconds;
            if (agent.Refused)
            {
                stop.Set(FirstLine(agent.FinalText));
                output.Write("   CUT OFF", ConsoleColor.Yellow);
                output.Line($"  {agent.Steps} steps, {agentSeconds:0}s, {Tokens(promptTokens + completionTokens)} tokens. The server takes no more requests, so this run does not count.");
                output.Line($"   workdir: {work}\n");
                return null;
            }

            if (agent.ServerFailed)
            {
                output.Write("   CUT OFF", ConsoleColor.Yellow);
                output.Line($"  {agent.Steps} steps, {agentSeconds:0}s. The server did not answer, so this run does not count: " + FirstLine(agent.FinalText));
                TryDelete(work);
                return new RunResult { ServerFailed = true };
            }

            var changed = EvalGrader.Changes(before, EvalGrader.Snapshot(work));
            var failures = new List<string>();
            if (goal is not null && agent.Reason is not AgentStopReason.Cancelled and not AgentStopReason.Error)
            {
                if (goal.Status != GoalStatus.Done) failures.Add($"the goal was not reached ({goal.Status}): {goal.Detail}");
            }
            else if (agent.Reason != AgentStopReason.Completed)
            {
                failures.Add(agent.Reason switch
                {
                    AgentStopReason.Cancelled => $"the agent did not finish within {task.TimeoutMinutes:0.#} minutes" +
                        (clock.Silent > TimeSpan.Zero ? $" (and {Math.Min(clock.Silent.TotalMinutes, task.TimeoutMinutes):0.#} more for the time the server did not answer)" : ""),
                    AgentStopReason.Error => "the agent stopped with an error: " + FirstLine(agent.FinalText),
                    _ => "the agent stopped: " + agent.Reason,
                });
            }

            output.Line("   grading...");
            failures.AddRange(await EvalGrader.GradeAsync(task, work, agent.FinalText, changed, config.Build, CancellationToken.None));
            bool pass = failures.Count == 0;

            var result = new RunResult
            {
                Pass = pass,
                Steps = agent.Steps,
                Seconds = agentSeconds,
                SilentSeconds = clock.Silent.TotalSeconds,
                Stop = goal is null ? agent.Reason.ToString() : "Goal" + goal.Status,
                Rounds = goal?.Rounds.Count ?? 0,
                PromptTokens = promptTokens,
                CompletionTokens = completionTokens,
                CachedPromptTokens = cachedTokens,
                FirstStepSeconds = observer.FirstStepSeconds,
                LargestPrompt = observer.LargestPrompt,
                SubagentTokens = subagentTokens,
                Route = route,
                ToolCalls = observer.ToolCalls,
                ToolErrors = observer.ToolErrors,
                AutoCheckFailures = observer.AutoCheckFailures,
                Counters = counters,
                Failures = failures,
                Changed = changed,
                Workdir = pass ? null : work,
            };

            output.Write(pass ? "   PASS" : "   FAIL", pass ? ConsoleColor.Green : ConsoleColor.Red);
            output.Line($"  {agent.Steps} steps, {agentSeconds:0}s, {Tokens(promptTokens + completionTokens)} tokens, " +
                              $"{observer.ToolCalls} tool calls ({observer.ToolErrors} errors), stop: {result.Stop}" + (goal is null ? "" : $", {goal.Rounds.Count} rounds") +
                              (result.SilentSeconds > 0 ? $", {result.SilentSeconds:0}s without an answer from the server" : ""));
            if (counters.Count > 0) output.Line("   " + string.Join(", ", counters.Select(c => $"{c.Key} {c.Value}")));
            foreach (var f in failures) output.Line("   - " + f);
            if (pass) KeepTranscript(resultsDir, work, task.Name);
            if (pass) TryDelete(work);
            else output.Line($"   workdir: {work}");
            output.Line();
            return result;
        }

        /// <summary>Keeps what the model did in a run that passed, for "nexacoder export-trajectories".</summary>
        internal static void KeepTranscript(string resultsDir, string work, string task)
        {
            var folder = SessionStore.ForRepository(work, create: false).Folder;
            if (!Directory.Exists(folder)) return;
            try
            {
                // Subagents have transcripts too; the one with the user's request has a session file next to it.
                foreach (var file in Directory.GetFiles(folder, "*.jsonl").Where(f => File.Exists(Path.ChangeExtension(f, ".json"))))
                {
                    new TranscriptLog(file).WriteVerified("eval", task);
                    var target = Path.Combine(resultsDir, ExportCommand.EvalFolder, task + "-" + Path.GetFileName(file));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target, overwrite: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A read-only install folder: the run counts all the same.
            }
        }

        static string ResultsDir(string tasksDir) => Path.Combine(Path.GetDirectoryName(tasksDir)!, "results");

        /// <summary>Checks the server and, when tasks build, the build and test tools on each sample repository.</summary>
        static async Task<bool> PreflightAsync(NexaConfig config, IReadOnlyList<EvalTask> tasks)
        {
            Console.WriteLine("Preflight");
            var servers = new List<(string Name, LlmOptions Llm)> { ("server", config.Llm) };
            if (config.Agent.Subagent is { Enabled: true, Llm: { } subagent }) servers.Add(("subagent", config.Llm.With(subagent)));
            if (config.Llm.Escalation is { } escalation) servers.Add(("escalation", config.Llm.With(escalation)));
            foreach (var (server, llm) in servers)
            using (var client = new OpenAiChatClient(llm))
            using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3)))
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    await client.CompleteAsync(
                        new ChatRequest { Messages = new[] { ChatMessage.User("Reply with the single word OK.") }, MaxTokens = 256 }, null, timeout.Token);
                    Console.WriteLine($"  {server,-8}OK ({sw.Elapsed.TotalSeconds:0.0}s)");
                }
                catch (Exception ex)
                {
                    Fail(server, ex is OperationCanceledException ? "no answer within 3 minutes" : ex.Message);
                    Console.WriteLine("  Set llm.baseUrl and llm.model in nexacoder.json (or --base-url / --model), then try 'nexacoder ping'.");
                    return false;
                }
            }

            foreach (var baseDir in tasks.Where(t => t.NeedsBuild && t.BaseDir is not null).Select(t => t.BaseDir!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(baseDir);
                var work = NewWorkDir("preflight-" + name);
                EvalTask.CopyDirectory(baseDir, work);
                var sw = Stopwatch.StartNew();
                var report = await EvalGrader.RunCheckAsync(work, config.Build, test: true, CancellationToken.None);
                if (report.Outcome == CheckOutcome.Passed)
                {
                    Console.WriteLine($"  build   OK, sample '{name}' builds and {report.Tests?.Passed ?? 0} tests pass ({sw.Elapsed.TotalSeconds:0}s)");
                    TryDelete(work);
                    continue;
                }

                Fail("build", $"the sample repository '{name}' does not build and pass its tests, so the tasks cannot be graded:");
                foreach (var line in report.Text.Split('\n').Take(15)) Console.WriteLine("    " + line.TrimEnd());
                Console.WriteLine("  Needed: MSBuild and vstest.console.exe (Visual Studio 2019 or later, or Build Tools with the testing tools),");
                Console.WriteLine("  and the NuGet packages xunit 2.4.2, xunit.runner.visualstudio 2.4.5 and Microsoft.NET.Test.Sdk 16.11.0");
                Console.WriteLine("  (the same as NexaCoder's own tests). Set build.msBuildPath / build.vsTestPath in nexacoder.json if they are not found.");
                Console.WriteLine($"  workdir: {work}");
                return false;
            }

            Console.WriteLine();
            return true;
        }

        /// <summary>"eval --check-tasks": each task must fail as given and pass with its solution/ (or referenceAnswer). No model needed.</summary>
        static async Task<int> CheckTasksAsync(IReadOnlyList<EvalTask> tasks, BuildOptions build)
        {
            Console.WriteLine($"Checking {tasks.Count} task(s) without a model: the task as given must fail, its solution must pass.\n");
            int bad = 0;
            foreach (var task in tasks)
            {
                Console.WriteLine($"== {task.Name}  [{task.Category}]");
                var problems = task.Checks.OfType<JsonObject>()
                    .Select(c => c["type"]?.ToString() ?? "")
                    .Where(t => !EvalGrader.KnownChecks.Contains(t))
                    .Select(t => $"unknown check type '{t}'")
                    .ToList();
                var works = new List<string>();

                var unsolved = NewWorkDir(task.Name + "-unsolved");
                works.Add(unsolved);
                task.Prepare(unsolved);
                var first = await EvalGrader.GradeAsync(task, unsolved, "", Array.Empty<string>(), build, CancellationToken.None, stopAtFirstFailure: true);
                if (first.Count == 0) problems.Add("the task passes without any change");
                else Console.WriteLine("   as given: fails (" + first[0] + ")");

                if (!Directory.Exists(task.SolutionDir) && task.ReferenceAnswer is null)
                {
                    problems.Add("no solution/ folder or referenceAnswer to check the task with");
                }
                else
                {
                    var solved = NewWorkDir(task.Name + "-solution");
                    works.Add(solved);
                    task.Prepare(solved);
                    var before = EvalGrader.Snapshot(solved);
                    if (Directory.Exists(task.SolutionDir)) EvalTask.CopyDirectory(task.SolutionDir, solved);
                    var changed = EvalGrader.Changes(before, EvalGrader.Snapshot(solved));
                    var failures = await EvalGrader.GradeAsync(task, solved, task.ReferenceAnswer ?? "", changed, build, CancellationToken.None);
                    if (failures.Count == 0) Console.WriteLine("   solution: passes");
                    problems.AddRange(failures.Select(f => "solution: " + f));
                }

                if (problems.Count == 0)
                {
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine("   OK");
                    Console.ResetColor();
                    works.ForEach(TryDelete);
                }
                else
                {
                    bad++;
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine("   BROKEN");
                    Console.ResetColor();
                    foreach (var p in problems) Console.WriteLine("   - " + p);
                    foreach (var w in works) Console.WriteLine("   workdir: " + w);
                }

                Console.WriteLine();
            }

            Console.WriteLine(bad == 0 ? $"All {tasks.Count} task(s) are sound." : $"{bad} of {tasks.Count} task(s) are broken.");
            return bad == 0 ? 0 : 1;
        }

        /// <summary>The score (0-100): the mean of the tasks' pass rates; and the same per category.</summary>
        internal static (double Score, SortedDictionary<string, double> Categories) Score(IReadOnlyList<TaskResult> results)
        {
            static double Mean(IEnumerable<TaskResult> rs) => rs.Average(r => r.Runs.Count == 0 ? 0 : (double)r.Passed / r.Runs.Count) * 100;
            var categories = new SortedDictionary<string, double>(StringComparer.Ordinal);
            foreach (var group in results.GroupBy(r => r.Category)) categories[group.Key] = Mean(group);
            return (results.Count == 0 ? 0 : Mean(results), categories);
        }

        /// <summary>The score of the first run of every task, of the second, and so on: how far chance moves it.</summary>
        internal static IReadOnlyList<double> ScoreByRun(IReadOnlyList<TaskResult> results)
        {
            int rounds = results.Count == 0 ? 0 : results.Min(r => r.Runs.Count);
            return Enumerable.Range(0, rounds).Select(i => results.Average(r => r.Runs[i].Pass ? 100.0 : 0)).ToList();
        }

        static void PrintSummary(IReadOnlyList<TaskResult> results, double score, SortedDictionary<string, double> categories)
        {
            int nameWidth = Math.Max(4, results.Max(r => r.Name.Length));
            int categoryWidth = Math.Max(8, results.Max(r => r.Category.Length));
            Console.WriteLine("Summary");
            Console.WriteLine($"  {"Task".PadRight(nameWidth)}  {"Category".PadRight(categoryWidth)}  Pass   Steps   Time  Tokens");
            foreach (var r in results)
            {
                var runs = r.Runs;
                Console.Write($"  {r.Name.PadRight(nameWidth)}  {r.Category.PadRight(categoryWidth)}  ");
                Console.ForegroundColor = r.Passed == runs.Count ? ConsoleColor.Green : r.Passed == 0 ? ConsoleColor.Red : ConsoleColor.Yellow;
                Console.Write($"{r.Passed}/{runs.Count}".PadRight(5));
                Console.ResetColor();
                Console.WriteLine($"  {runs.Average(x => x.Steps),5:0.#}  {runs.Average(x => x.Seconds),4:0}s  {Tokens((long)runs.Average(x => x.PromptTokens + x.CompletionTokens)),6}");
            }

            Console.WriteLine();
            Console.WriteLine("  " + string.Join("   ", categories.Select(c => $"{c.Key} {c.Value:0}")));
            int passedTasks = results.Count(r => r.Passed == r.Runs.Count);
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"\nScore: {score:0.0} / 100  ({passedTasks}/{results.Count} tasks passed every run)");
            if (EvalCompare.Range(ScoreByRun(results)) is { } range) Console.WriteLine($"Score of each round: {range}. A difference smaller than that may be chance.");
            Console.ResetColor();
        }

        /// <summary>What the router chose, and what it ended with; null when it is off.</summary>
        internal static JsonObject? DescribeRoute(CodingAgent agent)
        {
            if (agent.Session.LastRoute is not { } route) return null;
            JsonArray Names(IEnumerable<string> names) => new(names.OrderBy(n => n, StringComparer.Ordinal).Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
            return new JsonObject
            {
                ["kind"] = route.Kind,
                ["start"] = Names(route.StartGroups),
                ["end"] = route.All ? new JsonArray("all") : Names(route.Groups),
                ["widened"] = new JsonArray(route.Widened.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
            };
        }

        internal static JsonObject BuildReport(NexaConfig config, int repeat, IReadOnlyList<TaskResult> results, double score, SortedDictionary<string, double> categories, int jobs = 1, int goalRounds = 0, string? stopped = null, int missingRuns = 0) =>
            new JsonObject
            {
                ["time"] = DateTimeOffset.Now.ToString("O"),
                ["model"] = config.Llm.Model,
                ["profile"] = NexaCoder.Core.Agent.ModelProfile.For(config).Name,
                ["thinking"] = config.Agent.Thinking,
                ["editStyle"] = config.Agent.EditStyle,
                ["revertWorseEdits"] = config.Agent.RevertWorseEdits,
                ["nextStepHints"] = NexaCoder.Core.Agent.NextStep.IsOn(config),
                ["recipes"] = Recipes.IsOn(config),
                ["skills"] = Skills.IsOn(config) ? config.Agent.Skills : "off",
                ["shortTools"] = ShortTools.IsOn(config),
                ["connectedCode"] = NexaCoder.Tools.CSharp.ConnectedCode.IsOn(config),
                ["codeFlow"] = config.Agent.CodeFlow,
                ["editVotes"] = EditVote.Answers(config),
                ["requestMapChars"] = config.Agent.LocateNames ? ModelProfile.EffectiveRequestMapChars(config) : 0,
                ["router"] = RouterOptions.IsOn(config),
                ["subagents"] = config.Agent.Subagent.Enabled ? string.Join(", ", SubagentKind.Allowed(config).Select(k => k.Name)) +
                    (config.Agent.Subagent.Llm is { } other ? $" with {config.Llm.With(other).Model}" : "") : "off",
                ["similarExample"] = config.Agent.SimilarExample && config.Agent.ExamplesFolder is not null,
                ["pipeline"] = FixPipeline.Mode(config) ?? "off",
                ["architect"] = config.Llm.Escalation is null && Architect.Mode(config) == "escalation" ? "off" : Architect.Mode(config) ?? "off",
                ["escalation"] = config.Llm.Escalation is { } stronger ? config.Llm.With(stronger).Model : "",
                ["baseUrl"] = config.Llm.BaseUrl,
                ["toolMode"] = config.Llm.ToolMode,
                ["contextWindow"] = config.Llm.ContextWindow,
                ["seed"] = config.Llm.Seed,
                ["repeat"] = repeat,
                ["jobs"] = jobs,
                ["goalRounds"] = goalRounds,
                ["stopped"] = stopped ?? "",
                ["missingRuns"] = missingRuns,
                ["goalAttempts"] = goalRounds > 0 ? Math.Max(1, config.Agent.Goal.Attempts) : 0,
                ["score"] = Round(score),
                ["scoreByRun"] = new JsonArray(ScoreByRun(results).Select(s => (JsonNode?)JsonValue.Create(Round(s))).ToArray()),
                ["categories"] = new JsonObject(categories.Select(c => new KeyValuePair<string, JsonNode?>(c.Key, Round(c.Value)))),
                ["passed"] = results.Count(r => r.Passed == r.Runs.Count),
                ["total"] = results.Count,
                ["tasks"] = new JsonArray(results.Select(r => (JsonNode)new JsonObject
                {
                    ["task"] = r.Name,
                    ["category"] = r.Category,
                    ["passRate"] = Round((double)r.Passed / r.Runs.Count, 3),
                    ["runs"] = new JsonArray(r.Runs.Select(x => (JsonNode)new JsonObject
                    {
                        ["pass"] = x.Pass,
                        ["steps"] = x.Steps,
                        ["seconds"] = Round(x.Seconds),
                        ["silentSeconds"] = Round(x.SilentSeconds),
                        ["stop"] = x.Stop,
                        ["promptTokens"] = x.PromptTokens,
                        ["completionTokens"] = x.CompletionTokens,
                        ["cachedPromptTokens"] = x.CachedPromptTokens,
                        ["firstStepSeconds"] = x.FirstStepSeconds is double first ? Round(first) : null,
                        ["largestPrompt"] = x.LargestPrompt,
                        ["subagentTokens"] = x.SubagentTokens,
                        ["rounds"] = x.Rounds,
                        ["route"] = x.Route?.DeepClone(),
                        ["toolCalls"] = x.ToolCalls,
                        ["toolErrors"] = x.ToolErrors,
                        ["autoCheckFailures"] = x.AutoCheckFailures,
                        ["counters"] = new JsonObject(x.Counters.Select(c => new KeyValuePair<string, JsonNode?>(c.Key, c.Value))),
                        ["failures"] = new JsonArray(x.Failures.Select(f => (JsonNode)f).ToArray()),
                        ["changed"] = new JsonArray(x.Changed.Select(f => (JsonNode)f).ToArray()),
                        ["workdir"] = x.Workdir,
                    }).ToArray()),
                }).ToArray()),
            };

        static void WriteReport(string tasksDir, JsonObject report)
        {
            var text = report.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            var name = $"{DateTime.Now:yyyyMMdd-HHmmss}.json";
            foreach (var dir in new[] { ResultsDir(tasksDir), Path.Combine(Path.GetTempPath(), "nexacoder-eval", "results") })
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, name), text);
                    Console.WriteLine($"Report: {Path.Combine(dir, name)}");
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A read-only install folder: fall back to the temp folder.
                }
            }
        }

        static string NewWorkDir(string name)
        {
            var dir = Path.Combine(Path.GetTempPath(), "nexacoder-eval", $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}");
            for (int i = 2; Directory.Exists(dir); i++) dir = Path.Combine(Path.GetTempPath(), "nexacoder-eval", $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}-{i}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        static void TryDelete(string dir)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A build process may still hold a file; the folder is in the temp directory anyway.
            }
        }

        static void Fail(string what, string message)
        {
            Console.Write($"  {what.PadRight(6)}  ");
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Write("FAILED");
            Console.ResetColor();
            Console.WriteLine(": " + message);
        }

        /// <summary>As decimal, so the report shows 4.1 and not 4.0999999999999996.</summary>
        static decimal Round(double value, int decimals = 1) => Math.Round((decimal)value, decimals);

        static string FirstLine(string text) => text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";

        static string Tokens(long n) => n >= 1000 ? $"{n / 1000.0:0.#}k" : n.ToString();

        internal sealed class TaskResult
        {
            public TaskResult(EvalTask task)
            {
                Name = task.Name;
                Category = task.Category;
            }

            public TaskResult(string name, string category)
            {
                Name = name;
                Category = category;
            }

            public string Name { get; }
            public string Category { get; }
            public List<RunResult> Runs { get; } = new();
            public int Passed => Runs.Count(r => r.Pass);
        }

        internal sealed class RunResult
        {
            public bool Pass { get; set; }
            public int Steps { get; set; }
            public double Seconds { get; set; }

            /// <summary>How much of it the server did not answer; the time limit was longer by that.</summary>
            public double SilentSeconds { get; set; }

            /// <summary>Cut off by the server: not a result.</summary>
            public bool ServerFailed { get; set; }
            public string Stop { get; set; } = "";
            public long PromptTokens { get; set; }
            public long CompletionTokens { get; set; }
            public long? CachedPromptTokens { get; set; }

            /// <summary>Time until the first reply was complete: shows a prompt the server had to read again.</summary>
            public double? FirstStepSeconds { get; set; }
            public JsonObject? Route { get; set; }

            /// <summary>The largest prompt of the main conversation, in tokens: what subagents are meant to keep small.</summary>
            public int LargestPrompt { get; set; }
            public long SubagentTokens { get; set; }

            /// <summary>Rounds of the goal; 0 when the task ran as one request.</summary>
            public int Rounds { get; set; }
            public int ToolCalls { get; set; }
            public int ToolErrors { get; set; }
            public int AutoCheckFailures { get; set; }
            public IReadOnlyList<KeyValuePair<string, int>> Counters { get; set; } = Array.Empty<KeyValuePair<string, int>>();
            public List<string> Failures { get; set; } = new();
            public List<string> Changed { get; set; } = new();
            public string? Workdir { get; set; }
        }

        /// <summary>Prints the tool calls and counts them; the automatic build after a turn is counted apart.</summary>
        sealed class EvalObserver : NullAgentObserver, IServerSilenceObserver
        {
            readonly HashSet<string> _automatic = new(StringComparer.Ordinal);
            readonly HashSet<string> _goalChecks = new(StringComparer.Ordinal);
            readonly EvalOutput _output;

            readonly EvalClock _clock;

            public EvalObserver(EvalOutput output, EvalClock clock)
            {
                _output = output;
                _clock = clock;
            }

            public void OnServerSilent(TimeSpan lost) => _clock.GiveBack(lost);

            readonly Stopwatch _watch = Stopwatch.StartNew();
            public double? FirstStepSeconds { get; private set; }

            // Not called for subagents.
            public int LargestPrompt { get; private set; }

            public override void OnUsage(TokenUsage usage)
            {
                FirstStepSeconds ??= _watch.Elapsed.TotalSeconds;
                LargestPrompt = Math.Max(LargestPrompt, usage.PromptTokens);
            }

            public int ToolCalls { get; private set; }
            public int ToolErrors { get; private set; }
            public int AutoCheckFailures { get; private set; }

            public override void OnToolCall(ToolCall call, string summary)
            {
                _output.Line("   > " + summary);
                if (summary.EndsWith("(automatic check)", StringComparison.Ordinal)) _automatic.Add(call.Id);
                else if (summary.EndsWith("(goal check)", StringComparison.Ordinal)) _goalChecks.Add(call.Id);
                else ToolCalls++;
            }

            public override void OnToolResult(ToolCall call, ToolResult result)
            {
                if (!result.IsError) return;
                _output.Line("     " + FirstLine(result.Output));
                if (_automatic.Contains(call.Id)) AutoCheckFailures++;
                else if (!_goalChecks.Contains(call.Id)) ToolErrors++;
            }

            public override void OnNotice(string message) => _output.Line("   ! " + message);
        }
    }
}
