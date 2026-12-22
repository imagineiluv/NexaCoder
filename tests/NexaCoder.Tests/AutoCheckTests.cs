using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class AutoCheckTests
    {
        /// <summary>Stands in for the build tool: returns scripted outcomes and records them like the real one.</summary>
        sealed class FakeBuildTool : ITool
        {
            readonly Queue<(CheckOutcome Outcome, bool Permanent, bool SetupOnly)> _outcomes = new();

            public int Runs { get; private set; }
            public List<bool> AutomaticRuns { get; } = new();

            public FakeBuildTool Then(CheckOutcome outcome, bool permanent = false, bool setupOnly = false)
            {
                _outcomes.Enqueue((outcome, permanent, setupOnly));
                return this;
            }

            public string Name => "build";
            public string Description => "fake build";
            public JsonObject Parameters { get; } = Schema.Object();
            public bool IsReadOnly => true;
            public string Summarize(ToolArgs args) => "build";

            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
            {
                Runs++;
                AutomaticRuns.Add(args.GetBool("automatic"));
                var (outcome, permanent, setupOnly) = _outcomes.Count > 0 ? _outcomes.Dequeue() : (CheckOutcome.Passed, false, false);
                var text = outcome switch
                {
                    CheckOutcome.Passed => "Build succeeded: fake (0.1s). 0 errors, 0 warnings.",
                    CheckOutcome.Failed => "Build FAILED: fake (0.1s). 1 error, 0 warnings.\nsrc/Calc.cs(1,20): error CS0103: The name 'c' does not exist in the current context",
                    _ => "No solution or project file in the repository, so there is nothing to build.",
                };
                var job = new CheckJob { IsDefaultTarget = outcome != CheckOutcome.Unavailable || !permanent, Display = "fake" };
                var report = new CheckReport(outcome, text) { ProblemIsPermanent = permanent, OnlySetupErrors = setupOnly };
                context.Verification.Record(job, report, context.Backups.Version);
                return Task.FromResult(new ToolResult(text, outcome != CheckOutcome.Passed));
            }
        }

        sealed class Recorder : NullAgentObserver
        {
            public List<string> Notices { get; } = new();
            public List<string> Calls { get; } = new();
            public override void OnNotice(string message) => Notices.Add(message);
            public override void OnToolCall(ToolCall call, string summary) => Calls.Add(summary);
        }

        static CodingAgent CreateAgent(TempRepo repo, ILlmClient llm, FakeBuildTool build, NexaConfig? config = null)
        {
            config ??= new NexaConfig();
            var context = repo.Context(config: config);
            var tools = new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new WriteTool()).Add(build);
            var prompt = new SystemPromptBuilder(repo.Root, config, "");
            return new CodingAgent(llm, tools, context, prompt);
        }

        static TempRepo RepoWithCalc()
        {
            var repo = new TempRepo();
            repo.Write("src/Calc.cs", "class Calc { int Add(int a, int b) => a + b; }\n");
            repo.Write("README.md", "# Calc\n");
            return repo;
        }

        [Fact]
        public async Task A_failing_build_after_an_edit_is_sent_back_until_it_is_fixed()
        {
            using var repo = RepoWithCalc();
            var build = new FakeBuildTool().Then(CheckOutcome.Failed).Then(CheckOutcome.Passed);
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + b", new_string = "a + c" })
                .ThenAnswer("Done.")
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + c", new_string = "a + b + 0" })
                .ThenAnswer("Fixed the build error.");
            var agent = CreateAgent(repo, llm, build);
            var observer = new Recorder();

            var result = await agent.RunAsync("change Add", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal("Fixed the build error.", result.FinalText);
            Assert.Equal(2, build.Runs);
            Assert.All(build.AutomaticRuns, Assert.True);
            Assert.Equal(2, observer.Calls.Count(c => c == "build"));

            var feedback = llm.Requests[3].Messages.Last();
            Assert.Equal(Roles.User, feedback.Role);
            Assert.StartsWith("[automatic check] You changed code, so the build ran automatically and failed:", feedback.Content);
            Assert.Contains("src/Calc.cs(1,20): error CS0103", feedback.Content);
        }

        static string Lines(string name, int count) => string.Join("\n", Enumerable.Range(1, count).Select(i => $"{name} {i}"));

        [Fact]
        public async Task A_larger_change_is_reviewed_once_and_the_first_answer_stands()
        {
            using var repo = RepoWithCalc();
            var build = new FakeBuildTool();
            var llm = new ScriptedLlm()
                .ThenCall("write", new { path = "notes.txt", content = Lines("note", 12) })
                .ThenAnswer("Wrote the notes.")
                .ThenAnswer("OK.");
            var agent = CreateAgent(repo, llm, build);

            var result = await agent.RunAsync("write twelve notes", new Recorder(), CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal("Wrote the notes.", result.FinalText);
            var review = llm.Requests[2].Messages.Last().Content!;
            Assert.StartsWith("[review]", review);
            Assert.Contains("The request:\nwrite twelve notes", review);
            Assert.Contains("+note 12", review);
            Assert.Equal("Wrote the notes.", agent.Session.History.Last().Content);
        }

        [Fact]
        public async Task What_the_review_finds_is_fixed_and_checked_but_not_reviewed_again()
        {
            using var repo = RepoWithCalc();
            var build = new FakeBuildTool();
            var llm = new ScriptedLlm()
                .ThenCall("write", new { path = "a.cs", content = "class A { }\n" })
                .ThenCall("write", new { path = "b.cs", content = "class B\n{\n" + string.Concat(Enumerable.Range(1, 9).Select(i => $"    int _{i};\n")) + "}\n" })
                .ThenAnswer("Added A and B.")
                .ThenCall("write", new { path = "c.cs", content = "class C { }\n" })
                .ThenAnswer("Added A, B and C.");
            var agent = CreateAgent(repo, llm, build);

            var result = await agent.RunAsync("add classes A, B and C", new Recorder(), CancellationToken.None);

            Assert.Equal("Added A, B and C.", result.FinalText);
            Assert.Equal(2, build.Runs);
            Assert.Equal(5, llm.Requests.Count);
        }

        [Fact]
        public async Task Self_review_can_be_turned_off()
        {
            using var repo = RepoWithCalc();
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm().ThenCall("write", new { path = "notes.txt", content = Lines("note", 12) }).ThenAnswer("Done.");

            var result = await CreateAgent(repo, llm, new FakeBuildTool(), config).RunAsync("notes", new Recorder(), CancellationToken.None);

            Assert.Equal("Done.", result.FinalText);
            Assert.Equal(2, llm.Requests.Count);
        }

        [Fact]
        public async Task No_check_without_changes_to_build_inputs()
        {
            using var repo = RepoWithCalc();
            var build = new FakeBuildTool();
            var llm = new ScriptedLlm()
                .ThenAnswer("Add returns the sum.")
                .ThenCall("read", new { path = "README.md" })
                .ThenCall("edit", new { path = "README.md", old_string = "# Calc", new_string = "# Calculator" })
                .ThenAnswer("Renamed the heading.");
            var agent = CreateAgent(repo, llm, build);

            await agent.RunAsync("what does Add do?", NullAgentObserver.Instance, CancellationToken.None);
            var result = await agent.RunAsync("rename the README heading", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(0, build.Runs);
        }

        [Fact]
        public async Task A_build_the_model_ran_itself_counts_as_the_check()
        {
            using var repo = RepoWithCalc();
            var build = new FakeBuildTool().Then(CheckOutcome.Passed);
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "int Add", new_string = "public int Add" })
                .ThenCall("build", new { })
                .ThenAnswer("Made Add public; the build passes.");
            var agent = CreateAgent(repo, llm, build);

            var result = await agent.RunAsync("make Add public", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(1, build.Runs);
            Assert.False(build.AutomaticRuns.Single());
        }

        [Fact]
        public async Task A_stronger_model_takes_over_when_the_check_keeps_failing_or_a_call_is_repeated()
        {
            using var repo = RepoWithCalc();
            var build = new FakeBuildTool().Then(CheckOutcome.Failed).Then(CheckOutcome.Passed);
            var config = new NexaConfig();
            config.Build.MaxFixAttempts = 0;
            var weak = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + b", new_string = "a + c" })
                .ThenAnswer("Done.");
            for (int i = 0; i < 5; i++) weak.ThenCall("read", new { path = "src/Calc.cs" });
            var strong = new ScriptedLlm()
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + c", new_string = "b + a" })
                .ThenAnswer("Fixed.")
                .ThenAnswer("It adds.");
            var agent = CreateAgent(repo, weak, build, config);
            agent.EscalateTo(strong, new LlmOptions { Model = "big" });
            var observer = new Recorder();

            var result = await agent.RunAsync("change Add", observer, CancellationToken.None);
            Assert.Equal((AgentStopReason.Completed, "Fixed."), (result.Reason, result.FinalText));
            Assert.Contains(observer.Notices, n => n.StartsWith("Handing over to big (llm.escalation)"));
            Assert.Contains("You take over", strong.Requests[0].Messages.Last().Content);

            result = await agent.RunAsync("what does it do?", observer, CancellationToken.None);
            Assert.Equal((AgentStopReason.Completed, "It adds."), (result.Reason, result.FinalText));
            Assert.Equal(8, weak.Requests.Count);
        }

        [Fact]
        public void Edits_that_only_add_errors_are_taken_back()
        {
            using var repo = new TempRepo();
            repo.Write("A.cs", "0");
            var context = repo.Context();
            var a = repo.Path_("A.cs");
            var worse = new WorseEdits(context);

            void Edit(string path, string text)
            {
                context.Backups.Save(path);
                System.IO.File.WriteAllText(path, text);
                context.Backups.Written(path);
                context.Tracker.Record(path);
            }

            string? Build(params string[] errors)
            {
                context.Verification.Record(new CheckJob(), new CheckReport(errors.Length == 0 ? CheckOutcome.Passed : CheckOutcome.Failed, "")
                {
                    Diagnostics = errors.Select(e => new BuildDiagnostic("error", "CS1", e, a, 1, 1, null, null)).ToList(),
                }, context.Backups.Version);
                return worse.AfterCheck();
            }

            // Errors from before the first edit say nothing about the edits.
            Assert.Null(Build("old"));
            Edit(a, "1");
            Assert.Null(Build("old", "x"));

            // One error went and others came up: that may be progress.
            Edit(a, "2");
            Assert.Null(Build("old", "y", "z"));

            Edit(a, "3");
            Edit(a, "4");
            Edit(repo.Path_("B.cs"), "new");
            Assert.Contains("3 error(s) before, 5 now", Build("old", "y", "z", "p", "q"));
            Assert.Equal("2", repo.Read("A.cs"));
            Assert.False(System.IO.File.Exists(repo.Path_("B.cs")));
            Assert.False(context.Tracker.HasRead(a));
            Assert.Equal(2, context.Backups.Count);

            // Not when someone else changed the file since.
            Edit(a, "5");
            System.IO.File.WriteAllText(a, "mine");
            Assert.Null(Build("old", "y", "z", "p"));
            Assert.Equal("mine", repo.Read("A.cs"));
        }

        [Fact]
        public async Task Gives_up_after_max_fix_attempts()
        {
            using var repo = RepoWithCalc();
            var build = new FakeBuildTool().Then(CheckOutcome.Failed).Then(CheckOutcome.Failed);
            var config = new NexaConfig();
            config.Build.MaxFixAttempts = 1;
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + b", new_string = "a + c" })
                .ThenAnswer("Done.")
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + c", new_string = "a + d" })
                .ThenAnswer("Fixed, I think.")
                .ThenAnswer("Add still does not build: c and d are not defined.");
            var agent = CreateAgent(repo, llm, build, config);
            var observer = new Recorder();

            var result = await agent.RunAsync("change Add", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.CheckFailed, result.Reason);
            Assert.Equal(2, build.Runs);
            Assert.Contains(observer.Notices, n => n.Contains("still fails after 1 fix attempt"));
            Assert.Equal("Add still does not build: c and d are not defined.", result.FinalText);
            var sent = llm.Requests.Last().Messages;
            Assert.Equal(MessageKind.Check, sent[sent.Count - 2].Kind);
            Assert.Contains("still fails after 1 fix attempt(s)", sent.Last().Content);
        }

        [Fact]
        public async Task Answers_that_the_error_is_unrelated_end_the_turn()
        {
            using var repo = RepoWithCalc();
            var build = new FakeBuildTool().Then(CheckOutcome.Failed);
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "int Add", new_string = "public int Add" })
                .ThenAnswer("Done.")
                .ThenAnswer("The remaining error in Other.cs was there before my change.");
            var agent = CreateAgent(repo, llm, build);

            var result = await agent.RunAsync("make Add public", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(1, build.Runs);
        }

        [Fact]
        public async Task An_unavailable_build_is_reported_once_and_switched_off()
        {
            using var repo = RepoWithCalc();
            var build = new FakeBuildTool().Then(CheckOutcome.Unavailable, permanent: true);
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + b", new_string = "b + a" })
                .ThenAnswer("Swapped.")
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "b + a", new_string = "a + b" })
                .ThenAnswer("Swapped back.");
            var agent = CreateAgent(repo, llm, build);
            var observer = new Recorder();

            var first = await agent.RunAsync("swap", observer, CancellationToken.None);
            var second = await agent.RunAsync("swap back", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, first.Reason);
            Assert.Equal(AgentStopReason.Completed, second.Reason);
            Assert.Equal(1, build.Runs);
            Assert.Single(observer.Notices, n => n.StartsWith("Automatic check skipped: No solution or project file"));
        }

        [Fact]
        public async Task Setup_errors_go_to_the_user_not_the_model()
        {
            using var repo = RepoWithCalc();
            var build = new FakeBuildTool().Then(CheckOutcome.Failed, setupOnly: true);
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + b", new_string = "b + a" })
                .ThenAnswer("Swapped.");
            var agent = CreateAgent(repo, llm, build);
            var observer = new Recorder();

            var result = await agent.RunAsync("swap", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Contains(observer.Notices, n => n.Contains("build setup"));
            Assert.Equal(3, llm.Requests.Count);
        }

        [Fact]
        public async Task The_check_can_be_switched_off()
        {
            using var repo = RepoWithCalc();
            var build = new FakeBuildTool();
            var config = new NexaConfig();
            config.Build.Verify = "off";
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + b", new_string = "b + a" })
                .ThenAnswer("Swapped.");
            var agent = CreateAgent(repo, llm, build, config);

            await agent.RunAsync("swap", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(0, build.Runs);
        }

        [Fact]
        public void Build_inputs_are_code_and_project_files()
        {
            Assert.True(VerificationState.IsBuildInput(@"C:\r\src\A.cs"));
            Assert.True(VerificationState.IsBuildInput(@"C:\r\src\App.csproj"));
            Assert.True(VerificationState.IsBuildInput(@"C:\r\Directory.Build.props"));
            Assert.True(VerificationState.IsBuildInput(@"C:\r\global.json"));
            Assert.False(VerificationState.IsBuildInput(@"C:\r\README.md"));
            Assert.False(VerificationState.IsBuildInput(@"C:\r\appsettings.json"));
        }
    }
}
