using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Subagents;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class SubagentTests
    {
        sealed class Notices : NullAgentObserver
        {
            public List<string> Texts { get; } = new();
            public override void OnNotice(string message) => Texts.Add(message);
        }

        static NexaConfig Config(Action<SubagentOptions>? set = null)
        {
            var config = new NexaConfig();
            config.Agent.Subagent.Enabled = true;
            config.Agent.SelfReview = false;
            config.Build.Verify = "off";
            set?.Invoke(config.Agent.Subagent);
            return config;
        }

        static (CodingAgent Agent, ToolContext Context) Create(TempRepo repo, ILlmClient llm, NexaConfig config, IApprovalPrompt? prompt = null)
        {
            var context = repo.Context(prompt is null, prompt, config);
            var session = new AgentSession();
            var tools = StandardTools.Create().Add(new TodoWriteTool(session));
            var builder = new SystemPromptBuilder(repo.Root, config, "");
            tools.Add(new SubagentTool(new SubagentRunner(llm, tools, builder, session), session, config));
            return (new CodingAgent(llm, tools, context, builder, session), context);
        }

        static string LastResult(ScriptedLlm llm, int request) => llm.Requests[request].Messages.Last(m => m.Role == Roles.Tool).Content!;

        static string[] Names(ScriptedLlm llm, int request) => llm.Requests[request].Tools.Select(t => t.Name).ToArray();

        [Fact]
        public async Task A_report_without_a_look_at_the_code_says_so()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x\n");
            var llm = new ScriptedLlm()
                .ThenCall("subagent", new { task = "What is in a.txt?" })
                .ThenAnswer("A list of names.")
                .ThenCall("subagent", new { task = "What is in a.txt?" })
                .ThenCall("read", new { path = "gone.txt" })
                .ThenAnswer("There is no such file.")
                .ThenCall("subagent", new { task = "What does a.txt hold?" })
                .ThenCall("read", new { path = "a.txt" })
                .ThenAnswer("An x (a.txt:1).")
                .ThenAnswer("done");
            var (agent, context) = Create(repo, llm, Config());

            await agent.RunAsync("look into it", new NullAgentObserver(), CancellationToken.None);

            const string guess = ", so the report below is a guess. Check it with your own tools before you use it.\n";
            Assert.Equal("[subagent explore: 1 step]\nIt has not looked at any code (it called no tool)" + guess + "A list of names.", LastResult(llm, 2));

            // Not a finished one: the same task is done again instead of repeating its report.
            Assert.Equal("[subagent explore: 2 steps, 1 failed tool call]\nIt has not looked at any code (every tool call failed)" + guess + "There is no such file.", LastResult(llm, 5));
            Assert.Equal("[subagent explore: 2 steps]\nAn x (a.txt:1).", LastResult(llm, 8));
            Assert.Equal(2, context.Stats[AgentStats.SubagentUnseen]);
        }

        [Fact]
        public async Task Only_the_report_comes_back()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "secret of the file\n");
            var llm = new ScriptedLlm()
                .ThenCall("subagent", new { task = "What is in a.txt?", paths = "a.txt" })
                .ThenCall("read", new { path = "a.txt" })
                .ThenCall("read", new { path = "missing.txt" })
                .Then(new ChatResponse { Content = "It holds a note (a.txt:1).", Usage = new TokenUsage(100, 10) })
                .ThenAnswer("done");
            var (agent, context) = Create(repo, llm, Config());
            var notices = new Notices();

            var run = await agent.RunAsync("look into it", notices, CancellationToken.None);

            Assert.Equal("done", run.FinalText);
            Assert.Equal("[subagent explore: 3 steps, 1 failed tool call]\nIt holds a note (a.txt:1).", LastResult(llm, 4));
            Assert.DoesNotContain(agent.Session.History, m => (m.Content ?? "").Contains("secret of the file"));
            Assert.Equal("[For context only, what the user asked the other agent for]\nlook into it\n\n[Your task]\nWhat is in a.txt?\n\nLook here first: a.txt", llm.Requests[1].Messages.Last().Content);
            Assert.StartsWith("You are a subagent of NexaCoder", llm.Requests[1].Messages[0].Content);
            Assert.Equal(new[] { "read", "file_info", "glob", "grep", "outline", "find_symbol", "find_references", "compare_projects" }, Names(llm, 1));
            Assert.Contains("[subagent explore] read a.txt", notices.Texts);
            Assert.Equal((100L, 10L), (agent.Session.TotalPromptTokens, agent.Session.TotalCompletionTokens));
            Assert.Null(agent.Session.LastUsage);
            Assert.Equal(110L, agent.Session.SubagentTokens);
            Assert.Equal("It holds a note (a.txt:1).".Length, context.Stats[AgentStats.SubagentReportChars]);
            Assert.Equal((1, 3), (context.Stats["subagent.explore"], context.Stats[AgentStats.SubagentSteps]));
        }

        [Fact]
        public async Task The_parents_turn_undo_and_read_files_are_left_alone()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "one\n");
            repo.Write("b.txt", "two\n");
            var llm = new ScriptedLlm()
                .ThenAnswer("hello")
                .ThenCall("read", new { path = "a.txt" })
                .ThenCall("edit", new { path = "a.txt", old_string = "one", new_string = "1" })
                .ThenCall("subagent", new { task = "read b.txt" })
                .ThenCall("read", new { path = "b.txt" })
                .ThenAnswer("b.txt:1 says two")
                .ThenCall("edit", new { path = "b.txt", old_string = "two", new_string = "2" })
                .ThenCall("write", new { path = "c.txt", content = "3\n" })
                .ThenAnswer("done");
            var (agent, context) = Create(repo, llm, Config());
            await agent.RunAsync("hi", NullAgentObserver.Instance, CancellationToken.None);
            await agent.RunAsync("change them", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(2, context.Backups.CurrentTurn);
            Assert.Equal(2, agent.Session.Turns);

            // The subagent read b.txt, the parent did not.
            Assert.StartsWith("ERROR", LastResult(llm, 7));
            Assert.Equal("two\n", repo.Read("b.txt"));
            Assert.All(context.Backups.Changes, c => Assert.Equal(2, c.Turn));
        }

        [Fact]
        public async Task A_subagent_cannot_change_files_or_start_another()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .ThenCall("subagent", new { task = "check it", kind = "review" })
                .ThenCall("write", new { path = "x.txt", content = "x" })
                .ThenCall("run_command", new { command = "echo x> x.txt" })
                .ThenCall("subagent", new { task = "you do it" })
                .ThenAnswer("not possible")
                .ThenAnswer("done");
            var (agent, _) = Create(repo, llm, Config());
            await agent.RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(new[] { "read", "file_info", "glob", "grep", "outline", "find_symbol", "find_references", "compare_projects", "build", "test", "changes" }, Names(llm, 1));
            Assert.All(new[] { 2, 3, 4 }, i => Assert.StartsWith("ERROR: Unknown tool", LastResult(llm, i)));
            Assert.False(System.IO.File.Exists(repo.Path_("x.txt")));
        }

        [Fact]
        public async Task A_review_the_model_asks_for_gets_the_changes_of_this_request()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .ThenCall("write", new { path = "old.txt", content = "from before\n" })
                .ThenAnswer("done")
                .ThenCall("write", new { path = "new.txt", content = "of now\n" })
                .ThenCall("subagent", new { task = "check it", kind = "review", paths = "new.txt" })
                .ThenAnswer("OK")
                .ThenAnswer("done");
            var (agent, _) = Create(repo, llm, Config());
            await agent.RunAsync("Write the first file.", NullAgentObserver.Instance, CancellationToken.None);
            await agent.RunAsync("Write the second file.", NullAgentObserver.Instance, CancellationToken.None);

            var given = llm.Requests[4].Messages.Last().Content!;
            Assert.StartsWith("[What the user asked for]\nWrite the second file.\n\n[What was changed for it]\n", given);
            Assert.Contains("+of now", given);
            Assert.DoesNotContain("from before", given);
            Assert.EndsWith("\n\n[Your task]\ncheck it\n\nLook here first: new.txt", given);
        }

        [Fact]
        public async Task An_architect_writes_the_instructions_and_the_main_model_carries_them_out()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "one\n");
            var config = new NexaConfig();
            config.Agent.Thinking = "adaptive";
            config.Agent.SelfReview = false;
            var context = repo.Context(config: config);
            var session = new AgentSession();
            var tools = StandardTools.Create();
            var prompt = new SystemPromptBuilder(repo.Root, config, "");
            var big = new ScriptedLlm().ThenCall("read", new { path = "a.txt" }).ThenCall("edit", new { path = "a.txt", old_string = "one", new_string = "x" }).ThenAnswer("1. a.txt:1 replace one with two.").ThenAnswer("**NO CHANGE**");
            var small = new ScriptedLlm()
                .ThenCall("read", new { path = "a.txt" }).ThenCall("edit", new { path = "a.txt", old_string = "one", new_string = "two" }).ThenAnswer("Done.")
                .ThenAnswer("It is a file.").ThenAnswer("Renamed.").ThenAnswer("Nothing to do.");
            var other = config.Llm.With(new System.Text.Json.Nodes.JsonObject { ["model"] = "big" });
            var agent = new CodingAgent(small, tools, context, prompt, session) { Architect = new Architect(new SubagentRunner(big, tools, prompt, session, otherModel: other), context), Recipes = new Recipes() };
            config.Agent.Recipes = "on";
            Task Ask(string request) => agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            await Ask("Fix a.txt: it should say two");
            Assert.Equal("two\n", repo.Read("a.txt"));
            var asked = big.Requests[0];
            Assert.Equal("Fix a.txt: it should say two", asked.Messages.Last().Content);
            Assert.Contains("Instructions of at most 800 words", asked.Messages[0].Content);
            Assert.DoesNotContain("At most 300 words", asked.Messages[0].Content);
            Assert.DoesNotContain(asked.Tools, t => t.Name is "edit" or "write" or "run_command" or "build");
            Assert.All(big.Requests, r => Assert.False(r.ThinkLess));
            Assert.Contains("unknown tool", big.Requests[2].Messages.Last().Content!, System.StringComparison.OrdinalIgnoreCase);

            var note = small.Requests[0].Messages.Reverse().Skip(1).First().Content!;
            Assert.StartsWith("[note] Another model looked at the code", note);
            Assert.EndsWith("\n\n1. a.txt:1 replace one with two.", note);
            Assert.DoesNotContain(small.Requests[0].Messages, m => m.Content!.Contains("Steps that work well"));

            await Ask("What is a.txt?");
            await Ask("rename Foo to Bar");
            Assert.Equal(3, big.Requests.Count);
            await Ask("Fix it again if needed");
            Assert.Equal(4, big.Requests.Count);
            Assert.Equal(2, context.Stats["subagent.architect"]);
            Assert.Contains("Steps that work well", small.Requests.Last().Messages.Reverse().Skip(1).First().Content); // no instructions: the recipe
        }

        [Fact]
        public async Task An_edit_subagent_changes_files_as_part_of_the_parents_request()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "one\n");
            var llm = new ScriptedLlm()
                .ThenAnswer("hello")
                .ThenCall("read", new { path = "a.txt" })
                .ThenCall("subagent", new { task = "write 1 instead of one in a.txt", kind = "edit" })
                .ThenCall("read", new { path = "a.txt" })
                .ThenCall("edit", new { path = "a.txt", old_string = "one", new_string = "1" })
                .ThenAnswer("changed a.txt:1")
                .ThenCall("edit", new { path = "a.txt", old_string = "1", new_string = "2" })
                .ThenAnswer("done")
                .ThenCall("subagent", new { task = "change it", kind = "edit" })
                .ThenAnswer("plan");
            var (agent, context) = Create(repo, llm, Config(o => o.Kinds.Add("edit")));
            await agent.RunAsync("hi", NullAgentObserver.Instance, CancellationToken.None);
            await agent.RunAsync("change it", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(new[] { "read", "file_info", "glob", "grep", "outline", "find_symbol", "find_references", "compare_projects", "edit", "replace_symbol", "write", "copy_file", "rename_symbol", "move_symbol", "build", "test", "changes" }, Names(llm, 3));
            Assert.Equal("[subagent edit: 3 steps]\nchanged a.txt:1\n\n[note] It changed: a.txt. Read these files again before you edit them.", LastResult(llm, 6));
            Assert.StartsWith("ERROR", LastResult(llm, 7)); // the parent read it before the change
            Assert.Equal(2, Assert.Single(context.Backups.Changes).Turn);
            agent.Undo.Undo(agent.Undo.PlanUndo()!);
            Assert.Equal("one\n", repo.Read("a.txt"));

            agent.Session.Mode = AgentMode.Plan;
            await agent.RunAsync("plan it", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Contains("disabled in plan mode", LastResult(llm, 9));
        }

        /// <summary>Asks for subagents in its first reply; each subagent's answer waits until all of them have asked.</summary>
        sealed class Together : ILlmClient
        {
            readonly string[] _tasks;
            readonly int _expected;
            readonly TaskCompletionSource<bool> _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int _requests, _running;

            public Together(int expected, params string[] tasks)
            {
                _expected = expected;
                _tasks = tasks;
            }

            public int Most { get; private set; }

            public async Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken)
            {
                if (Interlocked.Increment(ref _requests) == 1)
                {
                    return new ChatResponse { ToolCalls = _tasks.Select((t, i) => new ToolCall("c" + i, "subagent", "{\"task\":\"" + t + "\"}")).ToArray() };
                }

                var text = request.Messages.Last(m => m.Role == Roles.User).Content!;
                if (!request.Messages[0].Content!.StartsWith("You are a subagent", StringComparison.Ordinal)) return new ChatResponse { Content = "done" };
                if (request.Messages.Last().Role != Roles.Tool) return new ChatResponse { ToolCalls = new[] { new ToolCall("r", "read", "{\"path\":\"a.txt\"}") } };
                lock (_all) Most = Math.Max(Most, ++_running);
                if (Most == _expected) _all.TrySetResult(true);
                await Task.WhenAny(_all.Task, Task.Delay(10000, cancellationToken));
                lock (_all) _running--;
                return new ChatResponse { Content = "report on " + text.Split('\n').Last(), Usage = new TokenUsage(10, 1) };
            }
        }

        [Fact]
        public async Task Several_explorations_of_one_reply_run_at_the_same_time_and_keep_their_order()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "a\n");
            var llm = new Together(2, "one", "two", "three", "one");
            var (agent, context) = Create(repo, llm, Config(o => o.MaxParallel = 2));
            var run = await agent.RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal("done", run.FinalText);
            Assert.Equal(2, llm.Most);
            var reports = agent.Session.History.Where(m => m.Role == Roles.Tool).ToList();
            Assert.Equal(new[] { "c0", "c1", "c2", "c3" }, reports.Select(r => r.ToolCallId));
            Assert.Equal(new[] { "report on one", "report on two", "report on three", "report on one" }, reports.Select(r => r.Content!.Split('\n').Last()));
            Assert.Contains("same task before", reports[3].Content);
            Assert.Equal(3, context.Stats["subagent.explore"]);
            Assert.Equal(33L, agent.Session.SubagentTokens);
        }

        [Fact]
        public async Task Questions_come_one_at_a_time_and_always_holds_for_the_next()
        {
            var prompt = new Slow();
            var engine = new PermissionEngine(new PermissionRule[0], prompt, autoApprove: false);
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(() => engine.RequestAsync(new PermissionRequest("edit", i + ".txt", "Edit", null), CancellationToken.None))));
            Assert.All(results, r => Assert.True(r.Allowed));
            Assert.Equal((1, 1), (prompt.Asked, prompt.Most));
        }

        sealed class Slow : IApprovalPrompt
        {
            int _now;
            public int Asked { get; private set; }
            public int Most { get; private set; }

            public async Task<ApprovalDecision> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
            {
                Asked++;
                Most = Math.Max(Most, Interlocked.Increment(ref _now));
                await Task.Delay(50, cancellationToken);
                Interlocked.Decrement(ref _now);
                return new ApprovalDecision(ApprovalAnswer.Always);
            }
        }

        [Fact]
        public async Task A_subagent_can_have_a_model_of_its_own()
        {
            using var repo = new TempRepo();
            var config = Config();
            config.Llm.Model = "qwen3-coder-480b";
            var context = repo.Context(config: config);
            var session = new AgentSession();
            var tools = StandardTools.Create();
            var builder = new SystemPromptBuilder(repo.Root, config, "");
            var parentLlm = new ScriptedLlm().ThenCall("subagent", new { task = "look" }).ThenAnswer("done");
            var childLlm = new ScriptedLlm().ThenAnswer("found");
            var other = config.Llm.With(new System.Text.Json.Nodes.JsonObject { ["model"] = "qwen3-8b", ["toolMode"] = "text" });
            tools.Add(new SubagentTool(new SubagentRunner(childLlm, tools, builder, session, otherModel: other), session, config));

            await new CodingAgent(parentLlm, tools, context, builder, session).RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);

            Assert.EndsWith("found", LastResult(parentLlm, 1));
            Assert.DoesNotContain("outline", Names(childLlm, 0)); // the small profile
            Assert.Contains("## find_symbol", childLlm.Requests[0].Messages[0].Content); // its text tool mode
            Assert.Equal("qwen3-coder-480b", context.Config.Llm.Model);
        }

        [Fact]
        public async Task The_same_exploration_is_not_done_twice_unless_files_changed()
        {
            using var repo = new TempRepo();
            repo.Write("b.txt", "b\n");
            var llm = new ScriptedLlm()
                .ThenCall("subagent", new { task = "look" })
                .ThenCall("read", new { path = "b.txt" })
                .ThenAnswer("first")
                .ThenCall("subagent", new { task = " look " })
                .ThenCall("write", new { path = "a.txt", content = "a\n" })
                .ThenCall("subagent", new { task = "look" })
                .ThenCall("read", new { path = "b.txt" })
                .ThenAnswer("second")
                .ThenAnswer("done");
            var (agent, context) = Create(repo, llm, Config());
            await agent.RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Contains("same task before", LastResult(llm, 4));
            Assert.EndsWith("first", LastResult(llm, 4));
            Assert.EndsWith("second", LastResult(llm, 8));
            Assert.Equal(2, context.Stats["subagent.explore"]);
        }

        [Fact]
        public async Task Limits_on_steps_reports_and_calls_hold()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "a\n");
            var llm = new ScriptedLlm()
                .ThenCall("subagent", new { task = "one" })
                .ThenCall("read", new { path = "a.txt" })
                .ThenAnswer("half of it")
                .ThenCall("subagent", new { task = "two" })
                .ThenAnswer(new string('x', 900))
                .ThenCall("subagent", new { task = "three" })
                .ThenAnswer("done");
            var (agent, context) = Create(repo, llm, Config(o =>
            {
                o.MaxSteps.Explore = 1;
                o.MaxPerTurn = 2;
                o.MaxResultChars = 500;
            }));
            await agent.RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal("[subagent explore: 1 step]\nNot finished: it reached its limit of 1 steps. What it has so far:\nhalf of it", LastResult(llm, 3));
            Assert.Contains("report cut at 500 characters", LastResult(llm, 5));
            Assert.Contains("already used 2 subagents", LastResult(llm, 6));
            Assert.Equal(1, context.Stats[AgentStats.SubagentUnfinished]);
        }

        [Fact]
        public async Task Plan_mode_and_kinds_that_are_not_allowed()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .ThenCall("subagent", new { task = "look", kind = "review" })
                .ThenCall("task", new { task = "look" })
                .ThenAnswer("seen")
                .ThenAnswer("plan");
            var (agent, context) = Create(repo, llm, Config(o => o.Kinds = new List<string> { "explore", "fix" }));
            agent.Session.Mode = AgentMode.Plan;
            await agent.RunAsync("plan it", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Contains("no subagent of kind 'review'", LastResult(llm, 1));
            Assert.EndsWith("seen", LastResult(llm, 3));
            Assert.DoesNotContain("PLAN", llm.Requests[2].Messages[0].Content);
            Assert.Equal(new[] { "fix" }, SubagentKind.Unknown(context.Config.Agent.Subagent));
        }

        [Fact]
        public async Task Questions_say_who_asks()
        {
            using var repo = new TempRepo();
            repo.Write(".env", "KEY=1\n");
            var asked = new Asked();
            var llm = new ScriptedLlm()
                .ThenCall("subagent", new { task = "look" })
                .ThenCall("read", new { path = ".env" })
                .ThenAnswer("no access")
                .ThenCall("read", new { path = ".env" })
                .ThenAnswer("done");
            var (agent, _) = Create(repo, llm, Config(), asked);
            await agent.RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(2, asked.Titles.Count);
            Assert.StartsWith("[subagent explore] ", asked.Titles[0]);
            Assert.False(asked.Titles[1].StartsWith("[", StringComparison.Ordinal));
        }

        sealed class Asked : IApprovalPrompt
        {
            public List<string> Titles { get; } = new();

            public Task<ApprovalDecision> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
            {
                Titles.Add(request.Title);
                return Task.FromResult(new ApprovalDecision(ApprovalAnswer.No));
            }
        }

        /// <summary>Hands the first request to a subagent; every request after that waits until it is cancelled.</summary>
        sealed class Hanging : ILlmClient
        {
            readonly Action? _waiting;
            int _requests;

            public Hanging(Action? waiting = null) => _waiting = waiting;

            public async Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken)
            {
                if (_requests++ == 0) return new ChatResponse { ToolCalls = new[] { new ToolCall("c1", "subagent", "{\"task\":\"look\"}") } };
                if (_requests > 2) return new ChatResponse { Content = "went on" };
                _waiting?.Invoke();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("not reached");
            }
        }

        [Fact]
        public async Task A_subagent_out_of_time_does_not_stop_the_parent_but_the_user_stops_both()
        {
            using var repo = new TempRepo();
            var (agent, _) = Create(repo, new Hanging(), Config(o => o.TimeoutSeconds = 1));
            var run = await agent.RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(("went on", AgentStopReason.Completed), (run.FinalText, run.Reason));
            Assert.Contains("ran out of time (1 s)", agent.Session.History.Single(m => m.Role == Roles.Tool).Content);

            using var stop = new CancellationTokenSource();
            var (other, _) = Create(repo, new Hanging(stop.Cancel), Config());
            Assert.Equal(AgentStopReason.Cancelled, (await other.RunAsync("go", NullAgentObserver.Instance, stop.Token)).Reason);
        }

        [Fact]
        public void A_small_model_only_explores_and_the_tool_is_off_by_default()
        {
            var config = Config();
            config.Llm.Model = "qwen3-8b";
            Assert.Equal(new[] { SubagentKind.Explore }, SubagentKind.Allowed(config));
            Assert.False(new NexaConfig().Agent.Subagent.Enabled);
            using var repo = new TempRepo();
            using var host = NexaCoder.Tools.Hosting.AppHost.Create(repo.Root, new NexaConfig(), null);
            Assert.Null(host.Agent.Tools.Find("subagent"));
            using var on = NexaCoder.Tools.Hosting.AppHost.Create(repo.Root, Config(o => o.Kinds.Add("fix")), null);
            Assert.NotNull(on.Agent.Tools.Find("delegate"));
            Assert.Contains(on.Notices, n => n.Contains("no kind 'fix'"));
        }
    }
}
