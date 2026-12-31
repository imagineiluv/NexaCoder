using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class GoalTests
    {
        static (CodingAgent Agent, GoalRunner Runner) Create(TempRepo repo, ILlmClient llm, Action<GoalOptions>? set = null, SessionStore? store = null, IApprovalPrompt? prompt = null, AgentSession? session = null)
        {
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            config.Build.Verify = "off";
            config.Agent.Goal.Judge = "off";
            set?.Invoke(config.Agent.Goal);
            session ??= new AgentSession();
            var tools = StandardTools.Create().Add(new TodoWriteTool(session));
            var agent = new CodingAgent(llm, tools, repo.Context(prompt is null, prompt, config), new SystemPromptBuilder(repo.Root, config, ""), session, store: store);
            return (agent, new GoalRunner(agent, config.Agent.Goal));
        }

        static string Request(ScriptedLlm llm, int i) => llm.Requests[i].Messages.Last(m => m.Role == Roles.User).Content!;

        [Fact]
        public void Existing_goal_spec_constructor_and_factory_signatures_are_preserved()
        {
            Assert.NotNull(typeof(GoalSpec).GetConstructor(new[] { typeof(string), typeof(System.Collections.Generic.IEnumerable<IGoalCheck>) }));
            Assert.NotNull(typeof(GoalSpec).GetMethod("Create", new[] { typeof(string), typeof(System.Collections.Generic.IReadOnlyList<IGoalCheck>) }));
        }
        [Fact]
        public void Reads_a_goal_with_its_checks()
        {
            var spec = GoalSpec.Parse("Add cancel --check build --check \"test Order Tests\" --check run git diff --exit-code --check file a.txt lacks TODO");
            Assert.Equal("Add cancel", spec.Goal);
            Assert.Equal(new[] { "build", "test Order Tests", "run git diff --exit-code", "file a.txt lacks TODO" }, spec.Checks.Select(c => c.Text));
            foreach (var check in spec.Checks) Assert.Equal(check.Text, GoalChecks.Parse(check.Text).Text);

            Assert.Contains("at least one check", Assert.Throws<ArgumentException>(() => GoalSpec.Parse("Add cancel")).Message);
            Assert.Contains("what the goal is", Assert.Throws<ArgumentException>(() => GoalSpec.Parse("--check build")).Message);
            Assert.Throws<ArgumentException>(() => GoalSpec.Parse("x --check looks good"));
            Assert.Throws<ArgumentException>(() => GoalSpec.Parse("x --check file a has ("));
        }

        [Fact]
        public async Task Persistent_can_be_selected_for_one_goal_without_changing_defaults()
        {
            using var repo = new TempRepo();
            var spec = GoalSpec.Parse("--persistent Write it --check file a.txt");
            Assert.Equal("Write it", spec.Goal);
            var llm = new ScriptedLlm().ThenAnswer("BLOCKED: user input required.");
            var (agent, runner) = Create(repo, llm, store: SessionStore.ForRepository(repo.Root));
            var state = await runner.StartAsync(spec, NullAgentObserver.Instance, CancellationToken.None);
            Assert.Contains("persistentBudget", state.ToJson().ToJsonString());
            Assert.NotNull(state.ToJson()["persistentBudget"]);
            Assert.False(agent.Context.Config.Agent.Goal.CumulativeLimits);
        }

        [Fact]
        public void Persistent_cli_flag_is_reserved_for_run_goal()
        {
            var options = NexaCoder.Cli.CliOptions.Parse(new[] { "run", "--goal", "--persistent", "--check", "file a.txt", "Write it" });
            Assert.Equal("Write it", options.Prompt);
            Assert.Throws<ArgumentException>(() => NexaCoder.Cli.CliOptions.Parse(new[] { "run", "--persistent", "Write it" }));
            Assert.Throws<ArgumentException>(() => NexaCoder.Cli.CliOptions.Parse(new[] { "eval", "--goal", "--persistent" }));
        }
        [Fact]
        public async Task Goes_on_with_what_failed_until_every_check_passes()
        {
            using var repo = new TempRepo();
            repo.Write("note.txt", "x\n");
            var llm = new ScriptedLlm()
                .ThenCall("write", new { path = "a.txt", content = "one\n" }).ThenAnswer("Finished.")
                .ThenCall("write", new { path = "b.txt", content = "two\n" }).ThenAnswer("Now it is.");
            var (agent, runner) = Create(repo, llm, prompt: new FixedApproval(ApprovalAnswer.Yes));
            var state = await runner.StartAsync(GoalSpec.Parse("Write both, see @note.txt --check file a.txt has one --check file b.txt has two --check run exit 0"), NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(GoalStatus.Done, state.Status);
            Assert.Equal(new[] { "file b.txt has two failed", "all checks passed" }, state.Rounds.Select(r => r.Result));
            Assert.Equal(new[] { (1, 2, 1), (2, 2, 1) }, state.Rounds.Select(r => (r.Turn, r.Steps, r.FilesChanged)));
            Assert.Contains("- file a.txt has one", Request(llm, 0));
            var second = Request(llm, 2);
            Assert.Contains("Write both, see note.txt", second); // the file is not attached again
            Assert.Contains("b.txt does not exist", second);
            Assert.DoesNotContain("a.txt has", second);
            Assert.Single(agent.Session.History, m => m.Kind == MessageKind.Attachment);
        }

        /// <summary>Tests that fail while Total.cs is wrong and there is a test for it.</summary>
        sealed class FakeTests : ITool
        {
            public System.Collections.Generic.List<string?> Filters { get; } = new();
            public string Name => "test";
            public string Description => "fake tests";
            public System.Text.Json.Nodes.JsonObject Parameters { get; } = Schema.Object(("filter", Schema.String("x"), false));
            public bool IsReadOnly => true;
            public string Summarize(ToolArgs args) => "test";

            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
            {
                Filters.Add(args.GetString("filter"));
                bool failed = File.Exists(context.ResolvePath("Shop.Tests/TotalTests.cs")) && File.ReadAllText(context.ResolvePath("Shop/Total.cs")).Contains("wrong");
                var tests = new NexaCoder.Core.Build.TestRunSummary { Failed = failed ? 2 : 0 };
                if (failed)
                {
                    tests.Failures.Add(new NexaCoder.Core.Build.TestCaseResult("Shop.Tests.TotalTests.Adds_all(n: 2)", "Failed", "m", "", null));
                    tests.Failures.Add(new NexaCoder.Core.Build.TestCaseResult("Shop.Tests.OldTests.Was_red", "Failed", "m", "", null));
                }

                var report = new NexaCoder.Core.Build.CheckReport(failed ? NexaCoder.Core.Build.CheckOutcome.Failed : NexaCoder.Core.Build.CheckOutcome.Passed, failed ? "1 failed" : "Tests passed") { Tests = tests };
                context.Verification.Record(new NexaCoder.Core.Build.CheckJob { IsTest = true }, report, context.Backups.Version);
                return Task.FromResult(new ToolResult(report.Text, failed));
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task The_test_that_showed_the_bug_becomes_a_check(bool testFirst)
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Total.cs", "wrong");
            var test = new { path = "Shop.Tests/TotalTests.cs", content = "class TotalTests { void Adds_all(int n) { } }\n" };
            var fix = new { path = "Shop/Total.cs", content = "class Total { }\n" };
            var llm = new ScriptedLlm();
            if (testFirst) llm.ThenCall("write", test).ThenCall("test", new { filter = "Adds_all" }).ThenCall("read", new { path = "Shop/Total.cs" }).ThenCall("write", fix).ThenAnswer("Fixed.");
            else llm.ThenCall("read", new { path = "Shop/Total.cs" }).ThenCall("write", fix).ThenCall("write", test).ThenCall("test", new { filter = "Adds_all" }).ThenAnswer("Fixed.");
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            config.Build.Verify = "off";
            config.Agent.Goal.Judge = "off";
            var tests = new FakeTests();
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new WriteTool()).Add(tests), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));
            var state = await new GoalRunner(agent, config.Agent.Goal).StartAsync(GoalSpec.Parse("The total is wrong, fix it --check file Shop/Total.cs has class"), NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(GoalStatus.Done, state.Status);
            Assert.Contains("write a test that fails because of it", Request(llm, 0));
            Assert.Equal(testFirst ? new[] { "file Shop/Total.cs has class", "test FullyQualifiedName~Shop.Tests.TotalTests.Adds_all" } : new[] { "file Shop/Total.cs has class" }, state.Spec.Checks.Select(c => c.Text));
            Assert.Equal(testFirst ? new[] { "Adds_all", "FullyQualifiedName~Shop.Tests.TotalTests.Adds_all" } : new[] { "Adds_all" }, tests.Filters);
            Assert.Equal(state.Spec.Checks.Count, GoalState.FromJson(state.ToJson())!.Spec.Checks.Count);
        }

        [Theory]
        [InlineData("tests/Helper.cs", true)]
        [InlineData("Shop.Tests/Shop.Tests.csproj", true)]
        [InlineData("src/UnitTest1.cs", true)]
        [InlineData("src/OrderTests.cs", true)]
        [InlineData("src/Latest.cs", false)]
        [InlineData("src/Contest/A.cs", false)]
        [InlineData("src/Testing.cs", false)]
        public void Knows_test_files(string path, bool expected) => Assert.Equal(expected, BugReproduction.IsTestFile(path));

        [Fact]
        public async Task A_stronger_model_takes_over_a_goal_without_progress_and_keeps_it()
        {
            using var repo = new TempRepo();
            var weak = new ScriptedLlm().ThenAnswer("All good.").ThenAnswer("Still good.").ThenAnswer("Hello.");
            var strong = new ScriptedLlm()
                .ThenCall("write", new { path = "a.txt", content = "one\n" }).ThenAnswer("Half.")
                .ThenCall("write", new { path = "b.txt", content = "two\n" }).ThenAnswer("Done.");
            var (agent, runner) = Create(repo, weak);
            agent.EscalateTo(strong, new LlmOptions { Model = "big" });
            var state = await runner.StartAsync(GoalSpec.Parse("Write both --check file a.txt has one --check file b.txt has two"), NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal((GoalStatus.Done, 4), (state.Status, state.Rounds.Count));
            Assert.Equal((2, 4), (weak.Requests.Count, strong.Requests.Count));

            // The next request is the main model's again.
            Assert.Equal("Hello.", (await agent.RunAsync("hi", NullAgentObserver.Instance, CancellationToken.None)).FinalText);
        }

        [Fact]
        public async Task Stops_when_nothing_changes_or_the_model_needs_the_user()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm().ThenAnswer("All good.").ThenAnswer("Still good.").ThenAnswer("**BLOCKED:** which name?");
            var (agent, runner) = Create(repo, llm);
            var spec = GoalSpec.Parse("Write it --check file a.txt");
            var state = await runner.StartAsync(spec, NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal((GoalStatus.Blocked, 2), (state.Status, state.Rounds.Count));
            Assert.Contains("2 rounds changed no file", state.Detail);

            state = await runner.ResumeAsync(NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal((GoalStatus.Blocked, "which name?", 3), (state.Status, state.Detail, state.Rounds.Count));

            // Fixed by hand: resuming sees it without asking the model.
            repo.Write("a.txt", "");
            Assert.Equal(GoalStatus.Done, (await runner.ResumeAsync(NullAgentObserver.Instance, CancellationToken.None)).Status);
            Assert.Equal(3, llm.Requests.Count);
        }

        [Fact]
        public async Task Keeps_to_its_limits()
        {
            using var repo = new TempRepo();
            ScriptedLlm Busy()
            {
                var llm = new ScriptedLlm();
                for (int i = 0; i < 6; i++) llm.ThenCall("write", new { path = $"f{i}.txt", content = "x" }).ThenAnswer("ok");
                return llm;
            }

            var spec = GoalSpec.Parse("Write it --check file a.txt");
            var (_, rounds) = Create(repo, Busy(), o => o.MaxRounds = 3);
            var state = await rounds.StartAsync(spec, NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal((GoalStatus.LimitReached, 3), (state.Status, state.Rounds.Count));
            Assert.Contains("maxRounds", state.Detail);

            using var other = new TempRepo();
            var (_, steps) = Create(other, Busy(), o => o.MaxTotalSteps = 4);
            state = await steps.StartAsync(spec, NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal((GoalStatus.LimitReached, 4), (state.Status, state.Rounds.Sum(r => r.Steps)));
            Assert.Contains("maxTotalSteps", state.Detail);
        }

        static void Persistent(GoalOptions options) => options.CumulativeLimits = true;

        [Fact]
        public async Task Persistent_resume_cannot_reset_the_original_round_budget()
        {
            using var repo = new TempRepo();
            var store = SessionStore.ForRepository(repo.Root);
            var llm = new ScriptedLlm().ThenAnswer("First attempt.").ThenAnswer("Unexpected second attempt.");
            var (agent, runner) = Create(repo, llm, o => { Persistent(o); o.MaxRounds = 1; }, store);
            var state = await runner.StartAsync(GoalSpec.Parse("Write it --check file a.txt"), NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(GoalStatus.LimitReached, state.Status);
            var restored = store.Load(agent.Session.Id).Session;
            var resumedLlm = new ScriptedLlm().ThenAnswer("Unexpected retry.").ThenAnswer("Unexpected second retry.").ThenAnswer("Unexpected third retry.");
            var (_, resumed) = Create(repo, resumedLlm, o => { Persistent(o); o.MaxRounds = 9; }, store, session: restored);
            state = await resumed.ResumeAsync(NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(GoalStatus.LimitReached, state.Status);
            Assert.Single(state.Rounds);
            Assert.Empty(resumedLlm.Requests);
            Assert.False(File.Exists(repo.Path_("a.txt")));
        }

        [Fact]
        public async Task Persistent_work_does_not_start_without_a_writable_checkpoint()
        {
            using var repo = new TempRepo();
            var store = SessionStore.ForRepository(repo.Root);
            var llm = new ScriptedLlm().ThenAnswer("Unexpected model call.");
            var (agent, runner) = Create(repo, llm, o => { Persistent(o); o.MaxRounds = 1; }, store);
            Directory.CreateDirectory(store.PathFor(agent.Session.Id)); // fixed target cannot be replaced with a session file
            var state = await runner.StartAsync(GoalSpec.Parse("Write it --check file a.txt"), NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(GoalStatus.Stopped, state.Status);
            Assert.Contains("checkpoint", state.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(llm.Requests);
        }

        sealed class CheckpointProbe : ILlmClient
        {
            readonly string _path;
            public CheckpointProbe(string path) => _path = path;
            public string? Snapshot { get; private set; }
            public Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken)
            {
                Snapshot = File.Exists(_path) ? File.ReadAllText(_path) : null;
                return Task.FromResult(new ChatResponse { Content = "BLOCKED: user input required." });
            }
        }

        [Fact]
        public async Task Persistent_round_is_reserved_before_first_model_call_and_an_interrupted_round_is_not_replayed()
        {
            using var repo = new TempRepo();
            var session = new AgentSession();
            var store = SessionStore.ForRepository(repo.Root);
            var probe = new CheckpointProbe(store.PathFor(session.Id));
            var (_, runner) = Create(repo, probe, o => { Persistent(o); o.MaxRounds = 3; }, store, session: session);
            await runner.StartAsync(GoalSpec.Parse("Write it --check file a.txt"), NullAgentObserver.Instance, CancellationToken.None);
            Assert.NotNull(probe.Snapshot);
            var inFlight = System.Text.Json.Nodes.JsonNode.Parse(probe.Snapshot!)!;
            Assert.True((bool?)inFlight["goal"]?["persistentBudget"]?["inFlight"] == true);
            File.WriteAllText(store.PathFor(session.Id), probe.Snapshot!); // exactly the on-disk reservation observed before inference
            var restored = store.Load(session.Id).Session;
            var llm = new ScriptedLlm().ThenAnswer("Unexpected replay.");
            var (_, resumed) = Create(repo, llm, Persistent, store, session: restored);
            var state = await resumed.ResumeAsync(NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(GoalStatus.Stopped, state.Status);
            Assert.Contains("interrupted", state.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(llm.Requests);
            Assert.False(File.Exists(repo.Path_("a.txt")));
        }

        [Fact]
        public async Task Persistent_stale_or_missing_checkpoint_does_not_restart_work()
        {
            using var repo = new TempRepo();
            var store = SessionStore.ForRepository(repo.Root);
            var llm = new ScriptedLlm().ThenAnswer("BLOCKED: user input required.")
                .ThenCall("write", new { path = "a.txt", content = "finished" }).ThenAnswer("Done.");
            var (agent, runner) = Create(repo, llm, Persistent, store);
            await runner.StartAsync(GoalSpec.Parse("Write it --check file a.txt has finished"), NullAgentObserver.Instance, CancellationToken.None);
            var stale = store.Load(agent.Session.Id).Session;
            Assert.Equal(GoalStatus.Done, (await runner.ResumeAsync(NullAgentObserver.Instance, CancellationToken.None)).Status);
            var otherLlm = new ScriptedLlm().ThenAnswer("Unexpected retry.");
            var otherStore = SessionStore.ForRepository(repo.Root);
            var (_, other) = Create(repo, otherLlm, Persistent, otherStore, session: stale);
            var refused = await other.ResumeAsync(NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(GoalStatus.Stopped, refused.Status);
            Assert.Contains("checkpoint", refused.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(2, store.Load(agent.Session.Id).Session.Goal!.Rounds.Count);
            File.Delete(store.PathFor(agent.Session.Id));
            refused = await other.ResumeAsync(NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(GoalStatus.Stopped, refused.Status);
            Assert.Empty(otherLlm.Requests);
            Assert.False(File.Exists(store.PathFor(agent.Session.Id)));
        }

        sealed class GatedGoalLlm : ILlmClient
        {
            public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public async Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken)
            {
                Entered.TrySetResult(true);
                await Task.WhenAny(Release.Task, Task.Delay(5000, cancellationToken));
                return new ChatResponse { Content = "BLOCKED: user input required." };
            }
        }

        [Fact]
        public async Task Persistent_session_has_one_writer_even_across_store_instances()
        {
            using var repo = new TempRepo();
            var store = SessionStore.ForRepository(repo.Root);
            var (agent, runner) = Create(repo, new ScriptedLlm().ThenAnswer("BLOCKED: user input required."), Persistent, store);
            await runner.StartAsync(GoalSpec.Parse("Write it --check file a.txt"), NullAgentObserver.Instance, CancellationToken.None);
            var firstState = store.Load(agent.Session.Id).Session;
            var secondState = store.Load(agent.Session.Id).Session;
            var gated = new GatedGoalLlm();
            var (_, first) = Create(repo, gated, Persistent, SessionStore.ForRepository(repo.Root), session: firstState);
            var secondLlm = new ScriptedLlm().ThenAnswer("BLOCKED: unexpected parallel attempt.");
            var otherStore = SessionStore.ForRepository(repo.Root);
            var (_, second) = Create(repo, secondLlm, Persistent, otherStore, session: secondState);
            var active = first.ResumeAsync(NullAgentObserver.Instance, CancellationToken.None);
            try
            {
                Assert.Same(gated.Entered.Task, await Task.WhenAny(gated.Entered.Task, Task.Delay(Patience.Long)));
                Assert.Throws<IOException>(() => otherStore.Save(secondState));
                var refused = await second.ResumeAsync(NullAgentObserver.Instance, CancellationToken.None);
                Assert.Equal(GoalStatus.Stopped, refused.Status);
                Assert.Empty(secondLlm.Requests);
            }
            finally { gated.Release.TrySetResult(true); await active; }
        }
        [Fact]
        public async Task Persistent_changes_without_improved_checks_do_not_count_as_progress()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm();
            for (int i = 0; i < 4; i++) llm.ThenCall("write", new { path = $"unrelated{i}.txt", content = "x" }).ThenAnswer("Still working.");
            var (_, runner) = Create(repo, llm, o => { Persistent(o); o.MaxRounds = 4; o.NoProgressRounds = 2; }, SessionStore.ForRepository(repo.Root));
            var state = await runner.StartAsync(GoalSpec.Parse("Write the target --check file target.txt"), NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(GoalStatus.Blocked, state.Status);
            Assert.Equal(2, state.Rounds.Count);
            Assert.False(File.Exists(repo.Path_("unrelated2.txt")));
            state = await runner.ResumeAsync(NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(GoalStatus.Blocked, state.Status);
            Assert.Equal(2, state.Rounds.Count);
            Assert.Equal(4, llm.Requests.Count);
        }

        [Fact]
        public async Task Persistent_exhausted_time_or_missing_budget_cannot_run_even_a_resume_check()
        {
            using var repo = new TempRepo();
            var store = SessionStore.ForRepository(repo.Root);
            var (agent, runner) = Create(repo, new ScriptedLlm().ThenAnswer("BLOCKED: input required."), o => { Persistent(o); o.MaxMinutes = 1; }, store);
            await runner.StartAsync(GoalSpec.Parse("Work --check run echo check> marker.txt"), NullAgentObserver.Instance, CancellationToken.None);
            var path = store.PathFor(agent.Session.Id);
            var raw = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            raw["goal"]!["persistentBudget"]!["usedMilliseconds"] = 60000L;
            File.WriteAllText(path, raw.ToJsonString());
            var llm = new ScriptedLlm().ThenAnswer("Unexpected.");
            var (_, resumed) = Create(repo, llm, Persistent, store, session: store.Load(agent.Session.Id).Session);
            Assert.Equal(GoalStatus.LimitReached, (await resumed.ResumeAsync(NullAgentObserver.Instance, CancellationToken.None)).Status);
            Assert.False(File.Exists(repo.Path_("marker.txt")));
            raw = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            raw["goal"]!.AsObject().Remove("persistentBudget");
            File.WriteAllText(path, raw.ToJsonString());
            var (_, broken) = Create(repo, llm, Persistent, store, session: store.Load(agent.Session.Id).Session);
            Assert.Equal(GoalStatus.Stopped, (await broken.ResumeAsync(NullAgentObserver.Instance, CancellationToken.None)).Status);
            Assert.False(File.Exists(repo.Path_("marker.txt")));
            Assert.Empty(llm.Requests);
        }
        [Fact]
        public async Task Only_a_persistent_goal_leaves_a_lock_file()
        {
            using var repo = new TempRepo();
            var store = SessionStore.ForRepository(repo.Root);
            store.Save(new AgentSession());
            Assert.Empty(Directory.GetFiles(store.Folder, "*.lock"));
            var (agent, runner) = Create(repo, new ScriptedLlm().ThenAnswer("BLOCKED: user input required."), Persistent, store);
            await runner.StartAsync(GoalSpec.Parse("Write it --check file a.txt has finished"), NullAgentObserver.Instance, CancellationToken.None);
            Assert.Single(Directory.GetFiles(store.Folder, "*.lock"));
            using (new FileStream(store.PathFor(agent.Session.Id) + ".persistent.lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.ThrowsAny<IOException>(() => store.Save(agent.Session)); // another program works on it
            }
        }

        [Fact]
        public void A_malformed_persistent_marker_cannot_downgrade_to_legacy_resume()
        {
            var raw = new GoalState(GoalSpec.Parse("Write --check file a.txt"), 1).ToJson();
            raw["persistent"] = "invalid";
            raw.Remove("persistentBudget");
            var loaded = GoalState.FromJson(raw)!;
            Assert.NotNull(loaded.PersistentBudget);
            Assert.Equal(GoalStatus.Stopped, loaded.Status);
            Assert.Contains("checkpoint", loaded.Detail);
        }
        [Fact]
        public async Task Persistent_clean_pause_can_resume_within_the_remaining_budget()
        {
            using var repo = new TempRepo();
            var store = SessionStore.ForRepository(repo.Root);
            var llm = new ScriptedLlm().ThenAnswer("BLOCKED: user input required.")
                .ThenCall("write", new { path = "a.txt", content = "finished" }).ThenAnswer("Done.");
            var (_, runner) = Create(repo, llm, o => { Persistent(o); o.MaxTotalSteps = 3; }, store);
            var state = await runner.StartAsync(GoalSpec.Parse("Write it --check file a.txt has finished"), NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(GoalStatus.Blocked, state.Status);
            state = await runner.ResumeAsync(NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(GoalStatus.Done, state.Status);
            Assert.Equal(3, state.Rounds.Sum(r => r.Steps));
            Assert.Equal("finished", repo.Read("a.txt"));
        }
        [Fact]
        public async Task A_refused_command_stops_it_and_plan_mode_does_not_start_it()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm().ThenAnswer("done");
            var (agent, runner) = Create(repo, llm, prompt: new FixedApproval(ApprovalAnswer.No));
            var state = await runner.StartAsync(GoalSpec.Parse("x --check run exit 0"), NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(GoalStatus.Stopped, state.Status);
            Assert.Contains("a check cannot run", state.Detail);

            agent.Session.Mode = AgentMode.Plan;
            await Assert.ThrowsAsync<InvalidOperationException>(() => runner.StartAsync(state.Spec, NullAgentObserver.Instance, CancellationToken.None));

            using var stop = new CancellationTokenSource();
            stop.Cancel();
            agent.Session.Mode = AgentMode.Build;
            state = await runner.StartAsync(state.Spec, NullAgentObserver.Instance, stop.Token);
            Assert.Equal((GoalStatus.Stopped, "stopped by the user."), (state.Status, state.Detail));
        }

        [Fact]
        public async Task The_plan_and_the_goal_stay_in_view_from_round_to_round()
        {
            using var repo = new TempRepo();
            repo.Write("n.txt", "n\n");
            var llm = new ScriptedLlm()
                .ThenCall("todo_write", new { todos = new[] { new { content = "write b", status = "pending" } } })
                .ThenCall("write", new { path = "a.txt", content = "x" })
                .ThenAnswer("ok").ThenAnswer("ok").ThenAnswer("ok") // asked twice about the open item
                .ThenCall("read", new { path = "n.txt" })
                .ThenCall("write", new { path = "b.txt", content = "x" })
                .ThenAnswer("ok").ThenAnswer("ok").ThenAnswer("ok")
                .ThenCall("read", new { path = "n.txt" }).ThenAnswer("later");
            var (agent, runner) = Create(repo, llm);
            var state = await runner.StartAsync(GoalSpec.Parse("Write both --check file b.txt"), NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(GoalStatus.Done, state.Status);
            Assert.EndsWith("[goal] Write both (round 1/5)", llm.Requests[1].Messages.Last().Content);
            var second = llm.Requests[6].Messages.Last().Content;
            Assert.Contains("[your todo list]\n- [ ] write b", second);
            Assert.EndsWith("[goal] Write both (round 2/5, last check: file b.txt failed)", second);
            Assert.DoesNotContain(agent.Session.History, m => m.Role == Roles.Tool && m.Content!.Contains("[goal]"));

            await agent.RunAsync("something else", NullAgentObserver.Instance, CancellationToken.None);
            Assert.DoesNotContain("[goal]", llm.Requests.Last().Messages.Last().Content);
            Assert.DoesNotContain("[your todo list]", llm.Requests.Last().Messages.Last().Content);
        }

        [Fact]
        public async Task The_majority_of_verdicts_sends_the_work_back_once()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .ThenCall("write", new { path = "a.txt", content = "x" }).ThenAnswer("done")
                .ThenAnswer("{\"done\": true, \"missing\": []}")
                .ThenAnswer("Here: {\"done\": \"no\", \"missing\": [\"the second file\"]}")
                .ThenAnswer("{\"done\": false, \"missing\": [\"b.txt\"]}")
                .ThenAnswer("ok, done");
            var (agent, runner) = Create(repo, llm, o => o.Judge = "auto");
            var state = await runner.StartAsync(GoalSpec.Parse("Write two files --check file a.txt"), NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(GoalStatus.Done, state.Status);
            Assert.Equal(new[] { "judge: still missing: the second file", "all checks passed" }, state.Rounds.Select(r => r.Result));
            Assert.Equal(6, llm.Requests.Count); // no second verdict
            Assert.Equal("object", llm.Requests[2].JsonSchema!["type"]!.ToString());
            Assert.Contains("+x", Request(llm, 2));
            Assert.Contains("still missing: the second file", Request(llm, 5));
        }

        [Fact]
        public async Task A_goal_that_only_the_model_judges_gets_two_rounds()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm();
            for (int i = 0; i < 2; i++)
            {
                llm.ThenCall("write", new { path = i + ".txt", content = "x" }).ThenAnswer("done")
                    .ThenAnswer("{\"done\":false,\"missing\":[\"more\"]}").ThenAnswer("{\"done\":false,\"missing\":[\"more\"]}");
            }

            var (_, runner) = Create(repo, llm);
            var state = await runner.StartAsync(GoalSpec.Parse("Tidy up --check judge"), NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal((GoalStatus.LimitReached, 2), (state.Status, state.Rounds.Count));
        }

        [Theory]
        [InlineData("{\"test\":true,\"test_filter\":\"OrderTests\"}", "test OrderTests")]
        [InlineData("{\"test\":true,\"test_filter\":\"MadeUpTests\"}", "test")]
        [InlineData("{\"test\":false,\"test_filter\":\"\"}", null)]
        [InlineData("I do not know", null)]
        public async Task Proposes_checks_for_a_goal_without_any(string answer, string? test)
        {
            using var repo = new TempRepo();
            var (_, nothing) = Create(repo, new ScriptedLlm());
            Assert.Empty(await nothing.ProposeChecksAsync("Fix OrderTests", CancellationToken.None));

            repo.Write("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
            var (_, runner) = Create(repo, new ScriptedLlm().ThenAnswer(answer));
            var checks = await runner.ProposeChecksAsync("Fix OrderTests", CancellationToken.None);
            Assert.Equal(test is null ? new[] { "build" } : new[] { "build", test }, checks.Select(c => c.Text));
        }

        [Fact]
        public async Task Is_saved_with_the_session_and_undone_as_a_whole()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "zero\n");
            var store = new SessionStore(repo.Root, Path.Combine(repo.Root, ".nexacoder", "sessions"));
            var llm = new ScriptedLlm()
                .ThenAnswer("hello")
                .ThenCall("write", new { path = "b.txt", content = "one\n" }).ThenAnswer("ok")
                .ThenCall("write", new { path = "b.txt", content = "two\n" }).ThenAnswer("ok");
            var (agent, runner) = Create(repo, llm, o => o.MaxRounds = 2, store);
            await agent.RunAsync("hi", NullAgentObserver.Instance, CancellationToken.None);
            await runner.StartAsync(GoalSpec.Parse("Write three --check file b.txt has three"), NullAgentObserver.Instance, CancellationToken.None);

            var saved = store.Load(agent.Session.Id).Session.Goal!;
            Assert.Equal(agent.Session.Goal!.Describe(), saved.Describe());
            Assert.Equal((GoalStatus.LimitReached, 2, 2), (saved.Status, saved.StartTurn, saved.Rounds.Count));

            Assert.Empty(agent.Undo.ConflictsSince(saved.StartTurn));
            repo.Write("b.txt", "mine\n");
            Assert.Single(agent.Undo.ConflictsSince(saved.StartTurn));
            Assert.Empty(agent.Undo.UndoSince(saved.StartTurn).Failed);
            Assert.False(File.Exists(repo.Path_("b.txt")));
            Assert.Equal("hello", agent.Session.History.Last().Content);

            agent.Session.Goal.Status = GoalStatus.Running;
            store.Save(agent.Session);
            Assert.Equal(GoalStatus.Stopped, store.Load(agent.Session.Id).Session.Goal!.Status);
        }
    }
}
