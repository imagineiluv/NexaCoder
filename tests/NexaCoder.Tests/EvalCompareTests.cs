using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Cli;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The failure counters of the agent, and "eval --compare".</summary>
    public class EvalCompareTests
    {
        static async Task<ToolContext> RunAsync(TempRepo repo, ScriptedLlm llm, NexaConfig? config = null)
        {
            config ??= new NexaConfig();
            var context = repo.Context(config: config);
            var tools = new ToolRegistry().Add(new ReadTool()).Add(new EditTool());
            var agent = new CodingAgent(llm, tools, context, new SystemPromptBuilder(repo.Root, config, ""));
            await agent.RunAsync("go", new NullAgentObserver(), CancellationToken.None);
            return context;
        }

        [Fact]
        public async Task Edits_are_counted_by_how_they_matched()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "  one\n  two\n  two\n");
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "a.txt" })
                .ThenCall("edit", new { path = "a.txt", old_string = "three", new_string = "x" })
                .ThenCall("edit", new { path = "a.txt", old_string = "two", new_string = "x" })
                .ThenCall("edit", new { path = "a.txt", old_string = "  one\n", new_string = "  1\n" })
                .ThenCall("edit", new { path = "a.txt", old_string = "1  \ntwo", new_string = "1\n2" })
                .ThenAnswer("Done.");

            var stats = (await RunAsync(repo, llm)).Stats;

            Assert.Equal(1, stats[AgentStats.EditNotFound]);
            Assert.Equal(1, stats[AgentStats.EditAmbiguous]);
            Assert.Equal(1, stats["edit.match.exact"]);
            Assert.Equal(1, stats["edit.match.trimmed lines"]);
            Assert.Equal(4, stats.Snapshot().Count);
        }

        [Fact]
        public async Task Bad_calls_nudges_and_empty_answers_are_counted()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "one\n");
            var llm = new ScriptedLlm()
                .ThenCall("no_such_tool", new { path = "a.txt" })
                .ThenCall("read", new { file = "a.txt" })
                .Then(new ChatResponse { ToolCalls = new[] { new ToolCall("c1", "read", "{\"path\": ") } })
                .Then(new ChatResponse { ToolCalls = new[] { new ToolCall("c2", "read", "{\"path\": \"a.txt\"}") }, ToolCallsFromText = true })
                .ThenAnswer("")
                .ThenAnswer("Let me check the file.")
                .ThenAnswer("It says one.");

            var stats = (await RunAsync(repo, llm)).Stats;

            Assert.Equal(1, stats[AgentStats.CallsUnknownTool]);
            Assert.Equal(1, stats[AgentStats.CallsBadJson]);
            Assert.Equal(1, stats[AgentStats.CallsFromText]);
            Assert.Equal(1, stats[AgentStats.AnswerEmpty]);
            Assert.Equal(1, stats[AgentStats.NudgeAnnounced]);
            Assert.Equal(0, stats[AgentStats.CallsRepeatBlocked]);
        }

        [Fact]
        public async Task Blocked_repeats_are_counted()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "one\n");
            var llm = new ScriptedLlm();
            for (int i = 0; i < 3; i++) llm.ThenCall("read", new { path = "a.txt" });
            llm.ThenAnswer("Done.");

            Assert.Equal(1, (await RunAsync(repo, llm)).Stats[AgentStats.CallsRepeatBlocked]);
        }

        static JsonObject Report(string model, params (string Task, bool[] Passes, int NotFound)[] tasks)
        {
            var results = tasks.Select(t =>
            {
                var result = new EvalRunner.TaskResult(t.Task, "bugfix");
                result.Runs.AddRange(t.Passes.Select(p => new EvalRunner.RunResult
                {
                    Pass = p,
                    Steps = 4,
                    Stop = "Completed",
                    Counters = new[] { new KeyValuePair<string, int>(AgentStats.EditNotFound, t.NotFound) },
                }));
                return result;
            }).ToList();
            var (score, categories) = EvalRunner.Score(results);
            var config = new NexaConfig();
            config.Llm.Model = model;
            return EvalRunner.BuildReport(config, tasks[0].Passes.Length, results, score, categories);
        }

        [Fact]
        public void Later_measures_are_shown_only_where_a_report_has_them()
        {
            var before = Report("m", ("t", new[] { true }, 0));
            Assert.DoesNotContain("largestPrompt", EvalCompare.Render(before, before));
            var after = Report("m", ("t", new[] { true }, 0));
            after["router"] = true;
            after["subagents"] = "explore";
            after["tasks"]![0]!["runs"]![0]!["largestPrompt"] = 9000;
            var text = EvalCompare.Render(before, after);
            Assert.Matches(@"largestPrompt +0 +9,?000", text);
            Assert.Contains("repeat 1, router on, subagents explore)", text);
        }

        [Fact]
        public void Two_reports_are_compared_over_the_tasks_they_share()
        {
            var before = Report("old", ("a", new[] { true, false, false, false }, 3), ("b", new[] { true, true, true, true }, 1), ("gone", new[] { true, true, true, true }, 9));
            var after = Report("new", ("a", new[] { true, true, true, true }, 0), ("b", new[] { true, true, true, false }, 1));

            var text = EvalCompare.Render(before, after);

            Assert.Matches(@"a +25% +100%  better", text);
            Assert.Matches(@"b +100% +75%  WORSE", text);
            Assert.Matches(@"gone +100% +-", text);
            Assert.Contains("Score: 62.5 -> 87.5 (+25), over the 2 tasks in both reports", text);
            Assert.Matches(@"edit\.notFound +2 +0\.5", text);
            Assert.Matches(@"stop\.Completed +1 +1", text);
            Assert.DoesNotContain("chance", text);
            Assert.DoesNotContain("no counters", text);
        }

        [Fact]
        public void An_old_report_without_counters_and_few_runs_are_pointed_out()
        {
            var before = Report("old", ("a", new[] { true }, 0));
            foreach (var run in before["tasks"]![0]!["runs"]!.AsArray()) run!.AsObject().Remove("counters");

            var text = EvalCompare.Render(before, Report("new", ("a", new[] { true }, 1)));

            Assert.Contains("not measured", text);
            Assert.Contains("--repeat 3", text);
        }

        [Fact]
        public void Compare_takes_two_reports()
        {
            var options = CliOptions.Parse(new[] { "eval", "--compare", "a.json", "b.json" });

            Assert.True(options.Compare);
            Assert.Equal(new[] { "a.json", "b.json" }, options.Arguments);
            Assert.Throws<ArgumentException>(() => EvalCompare.Run(CliOptions.Parse(new[] { "eval", "--compare", "a.json" })));
        }
    }
}
