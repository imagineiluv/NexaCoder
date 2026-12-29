using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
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

            /// <summary>Say on which files it ran, as the real tool does; the record of a build and a test run fit together only then.</summary>
            public bool SaysInputs { get; set; }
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
                var job = new CheckJob { IsDefaultTarget = outcome != CheckOutcome.Unavailable || !permanent, Display = "fake", WorkingDirectory = SaysInputs ? context.Root : "" };
                var report = new CheckReport(outcome, text) { ProblemIsPermanent = permanent, OnlySetupErrors = setupOnly, InputFingerprint = SaysInputs ? VerificationInputs.Capture(context.Root) : null };
                context.Verification.Record(job, report, context.Backups.Version);
                return Task.FromResult(new ToolResult(text, outcome != CheckOutcome.Passed));
            }
        }

        /// <summary>Stands in for the test tool: fails so many times, then passes.</summary>
        sealed class FakeTestTool : ITool
        {
            int _failures;

            public FakeTestTool(int failures) => _failures = failures;

            public string Name => "test";
            public string Description => "fake test";
            public JsonObject Parameters { get; } = Schema.Object();
            public bool IsReadOnly => true;
            public string Summarize(ToolArgs args) => "test";

            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
            {
                bool passed = _failures-- <= 0;
                var text = passed ? "Tests passed: fake." : "Tests FAILED: fake. 1 failed, 7 passed.\nFAILED CalcTests.Adds\n  Expected: 3";
                // These scripts use an unfiltered default-target test call. Model the evidence the
                // real tool provides rather than treating a scope-less "passed" string as a suite receipt.
                var filter = args.GetString("filter");
                var job = new CheckJob
                {
                    IsTest = true, IsDefaultTarget = args.GetString("project") is null,
                    Filter = filter, Tool = "dotnet", WorkingDirectory = context.Root, Display = "fake",
                };
                var cases = new TestRunSummary();
                var source = context.ResolvePath("tests/bin/Debug/Calc.Tests.dll");
                var first = new TestCaseResult("CalcTests.Adds", passed ? "Passed" : "Failed", passed ? null : "Expected: 3", null, null)
                    { FullName = "CalcTests.Adds", Source = source };
                cases.Cases.Add(first);
                if (!passed) cases.Failures.Add(first);
                for (int i = 1; i <= 7; i++)
                    cases.Cases.Add(new TestCaseResult("CalcTests.Regression" + i, "Passed", null, null, null)
                        { FullName = "CalcTests.Regression" + i, Source = source });
                cases.Total = cases.Cases.Count;
                cases.Failed = cases.Failures.Count;
                cases.Passed = cases.Total - cases.Failed;
                var report = new CheckReport(passed ? CheckOutcome.Passed : CheckOutcome.Failed, text)
                {
                    Tests = cases, InputFingerprint = VerificationInputs.Capture(context.Root),
                };
                report = context.Verification.Record(job, report, context.Backups.Version);
                return Task.FromResult(new ToolResult(report.Text + (passed ? "" : "\n[note] What to look at."), report.Outcome != CheckOutcome.Passed));
            }
        }

        /// <summary>Stands in for the build tool: gives these errors until the text is in no file any more.</summary>
        sealed class BrokenBuildTool : ITool
        {
            readonly string _file, _wrong;
            readonly Func<ToolContext, BuildDiagnostic> _error;

            public BrokenBuildTool(string file, string wrong, Func<ToolContext, BuildDiagnostic> error) => (_file, _wrong, _error) = (file, wrong, error);

            public string Name => "build";
            public string Description => "fake build";
            public JsonObject Parameters { get; } = Schema.Object();
            public bool IsReadOnly => true;
            public string Summarize(ToolArgs args) => "build";

            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
            {
                bool passed = !System.IO.File.ReadAllText(context.ResolvePath(_file)).Contains(_wrong);
                var job = new CheckJob { IsTest = false, IsDefaultTarget = true, Tool = "dotnet", WorkingDirectory = context.Root, Display = "fake" };
                var report = new CheckReport(passed ? CheckOutcome.Passed : CheckOutcome.Failed, passed ? "Build passed: fake." : "Build FAILED: fake.")
                {
                    Diagnostics = passed ? Array.Empty<BuildDiagnostic>() : new[] { _error(context) }, InputFingerprint = VerificationInputs.Capture(context.Root),
                };
                report = context.Verification.Record(job, report, context.Backups.Version);
                return Task.FromResult(new ToolResult(report.Text, report.Outcome != CheckOutcome.Passed));
            }
        }

        [Theory]
        [InlineData("src/Calc.cs", "The error is not from my change. Done.", true)]
        [InlineData("src/Other.cs", "The error is not from my change. Done.", false)]
        [InlineData("src/Calc.cs", "It does not build. Shall I go on?", false)]
        public async Task An_answer_right_after_a_build_that_the_change_broke_is_not_the_end(string errorIn, string answer, bool asked)
        {
            using var repo = RepoWithCalc();
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            config.Build.Verify = "off";
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + b", new_string = "a - c" })
                .ThenCall("build", new { })
                .ThenAnswer(answer);
            if (asked) llm.ThenCall("edit", new { path = "src/Calc.cs", old_string = "a - c", new_string = "a - b" }).ThenCall("build", new { }).ThenAnswer("Fixed.");
            var context = repo.Context(config: config);
            var tools = new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new BrokenBuildTool("src/Calc.cs", "a - c", c => new BuildDiagnostic("error", "CS0103", "The name 'c' does not exist", c.ResolvePath(errorIn), 3, 5, null, null)));
            var agent = new CodingAgent(llm, tools, context, new SystemPromptBuilder(repo.Root, config, ""));

            var result = await agent.RunAsync("change Add", new Recorder(), CancellationToken.None);

            Assert.Equal(asked ? "Fixed." : answer, result.FinalText);
            Assert.Equal(asked ? 1 : 0, context.Stats[AgentStats.NudgeBuildFails]);
            if (asked) Assert.StartsWith("[note] The code does not build, and these errors are in what you changed:\nsrc/Calc.cs(3): CS0103: The name 'c' does not exist\nThey come from the change", llm.Requests[4].Messages.Last().Content);
        }

        [Fact]
        public async Task A_file_that_was_added_to_the_project_and_does_not_exist_is_from_the_change_too()
        {
            using var repo = RepoWithCalc();
            repo.Write("src/Calc.xml.csproj", "<Project>\n  <Compile Include=\"Calc.cs\" />\n</Project>\n");
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            config.Build.Verify = "off";
            const string line = "<Compile Include=\"Calc.cs\" />", more = line + "\n  <!-- OrderLine.cs -->";
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.xml.csproj" })
                .ThenCall("edit", new { path = "src/Calc.xml.csproj", old_string = line, new_string = more })
                .ThenCall("build", new { })
                .ThenAnswer("These errors are likely due to a build system issue.")
                .ThenCall("edit", new { path = "src/Calc.xml.csproj", old_string = more, new_string = line })
                .ThenCall("build", new { })
                .ThenAnswer("Fixed.");
            var context = repo.Context(config: config);
            var tools = new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new BrokenBuildTool("src/Calc.xml.csproj", "OrderLine.cs",
                c => new BuildDiagnostic("error", "CS2001", $"'{c.ResolvePath("src/OrderLine.cs")}' 소스 파일을 찾을 수 없습니다.", null, 0, 0, null, "CSC")));
            var agent = new CodingAgent(llm, tools, context, new SystemPromptBuilder(repo.Root, config, ""));

            Assert.Equal("Fixed.", (await agent.RunAsync("add a class", new Recorder(), CancellationToken.None)).FinalText);
            Assert.Contains("src/Calc.xml.csproj: you added OrderLine.cs there, and no such file exists. Take that line out, or write the file.", llm.Requests[4].Messages.Last().Content);
        }

        [Theory]
        [InlineData(1, "It fails as expected. Done.", true)]
        [InlineData(1, "Adds fails. Shall I change it?", false)]
        [InlineData(0, "Done.", false)]
        public async Task An_answer_right_after_a_failed_test_run_is_not_the_end(int failures, string answer, bool asked)
        {
            using var repo = RepoWithCalc();
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            config.Build.Verify = "off";
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + b", new_string = "a - b" })
                .ThenCall("test", new { })
                .ThenAnswer(answer);
            if (asked) llm.ThenCall("edit", new { path = "src/Calc.cs", old_string = "a - b", new_string = "b + a" }).ThenCall("test", new { }).ThenAnswer("Fixed.");
            var context = repo.Context(config: config);
            var tools = new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new FakeTestTool(failures));
            var agent = new CodingAgent(llm, tools, context, new SystemPromptBuilder(repo.Root, config, ""));

            var result = await agent.RunAsync("change Add", new Recorder(), CancellationToken.None);

            Assert.Equal(asked ? "Fixed." : answer, result.FinalText);
            Assert.Equal(asked ? 1 : 0, context.Stats[AgentStats.NudgeTestsFail]);
            if (!asked) return;
            var note = llm.Requests[4].Messages.Last().Content;
            Assert.StartsWith("[note] The last test run failed", note);
            Assert.Contains("FAILED CalcTests.Adds", note);
        }

        [Theory]
        [InlineData(1, "Corrected.", 1)]
        [InlineData(2, "Corrected.", 2)] // fails again, changed again
        [InlineData(1, "Corrected. Shall I run the tests?", 0)]
        public async Task Tests_that_failed_are_run_again_after_the_correction(int failures, string answer, int asked)
        {
            using var repo = RepoWithCalc();
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            config.Build.Verify = "off";
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + b", new_string = "a - b" })
                .ThenCall("test", new { })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a - b", new_string = "b + a" })
                .ThenAnswer(answer);
            for (int i = 1; i <= asked; i++)
            {
                llm.ThenCall("test", new { });
                if (i < asked) llm.ThenCall("edit", new { path = "src/Calc.cs", old_string = "b + a", new_string = "a + b" });
                llm.ThenAnswer(i < asked ? answer : "They pass.");
            }

            var context = repo.Context(config: config);
            var tools = new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new FakeTestTool(failures));
            var agent = new CodingAgent(llm, tools, context, new SystemPromptBuilder(repo.Root, config, ""));

            var result = await agent.RunAsync("change Add", new Recorder(), CancellationToken.None);

            Assert.Equal(asked > 0 ? "They pass." : answer, result.FinalText);
            Assert.Equal(asked, context.Stats[AgentStats.NudgeTestsAgain]);
            if (asked > 0) Assert.StartsWith("[note] The last test run failed, and the code was changed after it.", llm.Requests[5].Messages.Last().Content);
        }

        [Fact]
        public void An_unrelated_scoped_green_does_not_close_the_failed_test_obligation()
        {
            using var repo = RepoWithCalc();
            var context = repo.Context();
            var state = context.Verification;
            var path = repo.Path_("src/Calc.cs");
            var source = repo.Path_("tests/bin/Debug/Calc.Tests.dll");
            void Report(string method, bool passed, string? filter)
            {
                var test = new TestCaseResult(method, passed ? "Passed" : "Failed", null, null, null)
                    { FullName = method, Source = source };
                var summary = new TestRunSummary { Total = 1, Passed = passed ? 1 : 0, Failed = passed ? 0 : 1 };
                summary.Cases.Add(test);
                if (!passed) summary.Failures.Add(test);
                var report = new CheckReport(passed ? CheckOutcome.Passed : CheckOutcome.Failed, "")
                    { Tests = summary, InputFingerprint = VerificationInputs.Capture(context.Root) };
                state.Record(new CheckJob { IsTest = true, IsDefaultTarget = true, Filter = filter, Tool = "dotnet",
                    WorkingDirectory = context.Root }, report, context.Backups.Version);
            }

            Report("CalcTests.Adds", false, null);
            Assert.False(state.TestsOpen(context.Backups));
            context.Backups.Save(path);
            repo.Write("src/Calc.cs", "class Calc { int Add(int a, int b) => a + b; }");
            context.Backups.Written(path);
            Assert.True(state.TestsOpen(context.Backups));
            Report("OtherTests.Passes", true, "FullyQualifiedName=OtherTests.Passes");
            Assert.True(state.TestsOpen(context.Backups));
            Assert.Null(state.Verified(context.Backups));

            Report("CalcTests.Adds", true, null);
            Assert.False(state.TestsOpen(context.Backups));
            Assert.Equal("test", state.Verified(context.Backups));
        }

        [Theory]
        [InlineData(false, "tests/CalcTests.cs", true)]
        [InlineData(true, "tests/CalcTests.cs", false)]
        [InlineData(false, "src/More.cs", false)]
        public async Task Tests_that_were_written_are_run_before_the_end(bool ran, string file, bool asked)
        {
            using var repo = RepoWithCalc();
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            config.Build.Verify = "off";
            var llm = new ScriptedLlm().ThenCall("write", new { path = file, content = "class CalcTests { }\n" });
            if (ran) llm.ThenCall("test", new { });
            llm.ThenAnswer("Done.");
            if (asked) llm.ThenCall("test", new { }).ThenAnswer("They pass.");
            var context = repo.Context(config: config);
            var tools = new ToolRegistry().Add(new WriteTool()).Add(new FakeTestTool(0));
            var agent = new CodingAgent(llm, tools, context, new SystemPromptBuilder(repo.Root, config, ""));

            var result = await agent.RunAsync("write tests for Calc", new Recorder(), CancellationToken.None);

            Assert.Equal(asked ? "They pass." : "Done.", result.FinalText);
            Assert.Equal(asked ? 1 : 0, context.Stats[AgentStats.NudgeTestsNotRun]);
            if (asked) Assert.StartsWith("[note] tests/CalcTests.cs: tests were written or changed there", llm.Requests[2].Messages.Last().Content);
        }

        /// <summary>
        /// An 8B model wrote a test, only built, and said "all tests pass". The two reminders of its todo list had used up what one request may say, so
        /// nobody told it to run the test, which failed.
        /// </summary>
        [Fact]
        public async Task Open_todos_do_not_hide_tests_that_did_not_run()
        {
            using var repo = RepoWithCalc();
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            config.Build.Verify = "off";
            var session = new AgentSession();
            object Todos(string status) => new { todos = new[] { new { content = "Add a test", status } } };
            var llm = new ScriptedLlm()
                .ThenCall("todo_write", Todos("pending"))
                .ThenAnswer("Done.")                         // 1st reminder of the list
                .ThenCall("todo_write", Todos("in_progress"))
                .ThenAnswer("Done.")                         // 2nd reminder of the list
                .ThenCall("write", new { path = "tests/CalcTests.cs", content = "class CalcTests { }\n" })
                .ThenAnswer("All tests pass.")
                .ThenCall("test", new { })
                .ThenCall("todo_write", Todos("completed"))
                .ThenAnswer("Now they do.");
            var context = repo.Context(config: config);
            var tools = new ToolRegistry().Add(new WriteTool()).Add(new FakeTestTool(0)).Add(new TodoWriteTool(session));
            var agent = new CodingAgent(llm, tools, context, new SystemPromptBuilder(repo.Root, config, ""), session);

            var result = await agent.RunAsync("write tests for Calc", new Recorder(), CancellationToken.None);

            Assert.Equal("Now they do.", result.FinalText);
            Assert.Equal(2, context.Stats[AgentStats.NudgeTodos]);
            Assert.Equal(1, context.Stats[AgentStats.NudgeTestsNotRun]);
            Assert.StartsWith("[note] tests/CalcTests.cs: tests were written or changed there", llm.Requests[6].Messages.Last().Content);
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

        [Theory]
        [InlineData("b >= 5 ? a + b : a", true)]
        [InlineData("b > 5 ? a + b : a", false)]
        public async Task A_small_change_is_reviewed_when_a_limit_of_the_request_is_on_the_wrong_side(string code, bool right)
        {
            using var repo = RepoWithCalc();
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + b", new_string = code })
                .ThenAnswer("Done.");
            if (!right) llm.ThenCall("edit", new { path = "src/Calc.cs", old_string = "b > 5", new_string = "b >= 5" }).ThenAnswer("Fixed.");
            var agent = CreateAgent(repo, llm, new FakeBuildTool());

            await agent.RunAsync("Add only when b is 5 or more", new Recorder(), CancellationToken.None);

            Assert.Equal(right ? 0 : 1, agent.Context.Stats[AgentStats.ReviewBoundary]);
            Assert.Equal(right ? 0 : 1, agent.Context.Stats[AgentStats.EditWrongLimit]);
            Assert.Equal(!right, llm.Requests[2].Messages.Last().Content!.Contains("\n\n[note] The request says \"5 or more\"")); // right under the edit
            Assert.Contains("b >= 5", repo.Read("src/Calc.cs"));
            if (right) return;
            Assert.Contains("has to be put right:\nThe request says \"5 or more\", so exactly 5 goes with the higher values, but your change has `b > 5`", llm.Requests[3].Messages.Last().Content);
        }

        [Fact]
        public async Task A_wrong_limit_is_said_once_and_again_when_the_model_keeps_it()
        {
            using var repo = RepoWithCalc();
            const string Wrong = "b > 5 ? a + b : a";
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("write", new { path = "tests/CalcTests.cs", content = "class CalcTests { bool Big(int b) => b > 5; }\n" }) // what a test compares is its own matter
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + b", new_string = Wrong })
                .ThenCall("write", new { path = "src/Other.cs", content = "class Other { }\n" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = Wrong, new_string = Wrong })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "b > 5", new_string = "b >= 5" })
                .ThenAnswer("Done.").ThenAnswer("Done.").ThenAnswer("Done.");
            var agent = CreateAgent(repo, llm, new FakeBuildTool());

            await agent.RunAsync("Add only when b is 5 or more", new Recorder(), CancellationToken.None);

            var said = Enumerable.Range(2, 5).Select(i => llm.Requests[i].Messages.Last().Content!.Contains("[note] The request says \"5 or more\"")).ToList();
            Assert.Equal(new[] { false, true, false, true, false }, said);
            Assert.Equal(2, agent.Context.Stats[AgentStats.EditWrongLimit]);
            Assert.Equal(0, agent.Context.Stats[AgentStats.ReviewBoundary]);
        }

        [Theory]
        [InlineData("할인을 넣고 테스트도 추가해 주세요.", true)]
        [InlineData("단위 테스트를 작성해 줘", true)]
        [InlineData("테스트 코드도 같이 만들어 주세요", true)]
        [InlineData("Add a discount and add a unit test for it", true)]
        [InlineData("Write tests for Calc", true)]
        [InlineData("Fix Calc, with tests", true)]
        [InlineData("테스트는 추가하지 마세요", false)]
        [InlineData("테스트를 추가하지 말고 고쳐 줘", false)]
        [InlineData("테스트가 실패합니다. 고쳐 주세요.", false)]
        [InlineData("Do not add tests", false)]
        [InlineData("The tests fail, fix the code", false)]
        [InlineData("Add a test-data folder", false)]
        public void A_request_for_tests_is_recognised(string request, bool asks) => Assert.Equal(asks, CodingAgent.AsksForTests(request));

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task The_review_says_when_the_tests_that_were_asked_for_are_missing(bool written)
        {
            using var repo = RepoWithCalc();
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + b", new_string = "b + a" });
            object test = new { path = "tests/CalcTests.cs", content = "class CalcTests { }\n" };
            if (written) llm.ThenCall("write", test).ThenAnswer("Done.");
            else llm.ThenAnswer("Done.").ThenCall("write", test).ThenAnswer("Added.");
            var agent = CreateAgent(repo, llm, new FakeBuildTool());

            await agent.RunAsync("change Add and add a test", new Recorder(), CancellationToken.None);

            Assert.Equal(written ? 0 : 1, agent.Context.Stats[AgentStats.ReviewNoTests]);
            Assert.True(System.IO.File.Exists(repo.Path_("tests/CalcTests.cs")));
            if (!written) Assert.Contains("The request asks for tests, and no test file was changed.", llm.Requests[3].Messages.Last().Content);
        }

        [Theory]
        [InlineData("Add gives the wrong sum in the latest version, fix it", false, true)]
        [InlineData("Add의 합계가 틀립니다. 고쳐 주세요.", false, true)]
        [InlineData("Add gives the wrong sum, fix it", true, false)] // the code was changed too
        [InlineData("CalcTests expects the wrong sum, fix it", false, false)] // the mistake is in the test
        [InlineData("테스트의 기댓값이 틀립니다. 고쳐 주세요.", false, false)]
        [InlineData("Add a sum to Calc", false, false)]
        public async Task The_review_says_when_a_bug_was_fixed_in_the_tests_only(string request, bool codeToo, bool said)
        {
            using var repo = RepoWithCalc();
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("write", new { path = "tests/CalcTests.cs", content = "class CalcTests { int Three => 4; }\n" });
            object edit = new { path = "src/Calc.cs", old_string = "a + b", new_string = "b + a" };
            if (codeToo) llm.ThenCall("edit", edit);
            llm.ThenAnswer("Fixed.");
            if (said) llm.ThenCall("edit", edit).ThenAnswer("Now it is fixed.");
            var agent = CreateAgent(repo, llm, new FakeBuildTool());

            var result = await agent.RunAsync(request, new Recorder(), CancellationToken.None);

            Assert.Equal(said ? "Now it is fixed." : "Fixed.", result.FinalText);
            Assert.Equal(said ? 1 : 0, agent.Context.Stats[AgentStats.ReviewOnlyTests]);
            if (said) Assert.Contains("The request asks to fix the code, and only tests/CalcTests.cs was changed", llm.Requests[3].Messages.Last().Content);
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

        [Theory]
        [InlineData("qwen3-8b", "auto", true, 1)] // a window that throws builds: only a test that opens it tells
        [InlineData("qwen3-235b", "auto", true, 0)]
        [InlineData("qwen3-235b", "on", true, 1)]
        [InlineData("qwen3-8b", "off", true, 0)]
        [InlineData("qwen3-8b", "auto", false, 0)] // no test uses the code
        public async Task After_a_build_that_passes_the_tests_of_the_changed_code_run(string model, string setting, bool hasTests, int failures)
        {
            using var repo = new TempRepo();
            repo.Write("src/Calc.cs", "class Calc { int Add(int a, int b) => a - b; }\n");
            var config = new NexaConfig();
            config.Llm.Model = model;
            config.Build.RelatedTests = setting;
            config.Agent.SelfReview = false;
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a - b", new_string = "a * b" })
                .ThenAnswer("Done.");
            if (failures > 0) llm.ThenCall("edit", new { path = "src/Calc.cs", old_string = "a * b", new_string = "a + b" }).ThenAnswer("Now it adds.");
            for (int i = 0; i < 3; i++) llm.ThenAnswer("Done.");
            var build = new FakeBuildTool { SaysInputs = true };
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(build).Add(new FakeTestTool(failures: 1)), context, new SystemPromptBuilder(repo.Root, config, ""))
            {
                RelatedTests = _ => Task.FromResult<IReadOnlyList<string>>(hasTests ? new[] { "CalcTests" } : Array.Empty<string>()),
            };

            var result = await agent.RunAsync("Make Add add.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(failures, agent.Session.History.Count(m => m.Content?.StartsWith("[automatic check] You changed code, so the tests ran automatically and failed:\nTests FAILED") == true));
            Assert.Equal(failures, agent.Session.History.Count(m => m.Content?.StartsWith("[automatic check]") == true && m.Content.Contains("\n[note] What to look at.")));
            Assert.Equal(failures * 2, context.Stats[AgentStats.CheckRelated]); // once more after the correction
            Assert.Equal(failures, context.Stats[AgentStats.CheckRelatedFailed]);
            Assert.Equal(1 + failures, build.Runs);
        }

        [Fact]
        public async Task Tests_the_model_ran_after_its_change_do_not_run_again()
        {
            using var repo = new TempRepo();
            repo.Write("src/Calc.cs", "class Calc { int Add(int a, int b) => a - b; }\n");
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Agent.SelfReview = false;
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a - b", new_string = "a + b" })
                .ThenCall("test", new { filter = "related" });
            for (int i = 0; i < 4; i++) llm.ThenAnswer("Done.");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new FakeBuildTool()).Add(new FakeTestTool(failures: 0)), context, new SystemPromptBuilder(repo.Root, config, ""))
            {
                RelatedTests = _ => Task.FromResult<IReadOnlyList<string>>(new[] { "CalcTests" }),
            };

            await agent.RunAsync("Make Add add.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(0, context.Stats[AgentStats.CheckRelated]);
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

        /// <summary>A checker like an emulator's --check: a workflow with the port "yes" fails, with a message.</summary>
        const string Checker =
            "@echo off\r\n" +
            "findstr /c:\".yes\" flow.workflow >nul\r\n" +
            "if %errorlevel%==0 (\r\n" +
            "  echo flow.workflow: node 'check' has no port 'yes' ^(ports: true, false^)\r\n" +
            "  exit /b 2\r\n" +
            ")\r\n" +
            "echo flow.workflow is fine\r\n" +
            "exit /b 0\r\n";

        static NexaConfig WithCheck(string command = @".\check.cmd", string name = "workflows", params string[] files)
        {
            var config = new NexaConfig();
            config.Build.Checks.Add(new FileCheck { Name = name, Files = files.Length > 0 ? files.ToList() : new List<string> { "*.workflow" }, Command = command });
            return config;
        }

        static TempRepo RepoWithChecker()
        {
            var repo = RepoWithCalc();
            repo.Write("check.cmd", Checker);
            return repo;
        }

        [Fact]
        public async Task A_check_for_files_the_build_does_not_read_sends_its_failure_back_until_it_passes()
        {
            using var repo = RepoWithChecker();
            var build = new FakeBuildTool();
            var llm = new ScriptedLlm()
                .ThenCall("write", new { path = "flow.workflow", content = "check.yes -> done\n" })
                .ThenAnswer("Wrote the workflow.")
                .ThenCall("edit", new { path = "flow.workflow", old_string = "check.yes", new_string = "check.true" })
                .ThenAnswer("Fixed the port.");
            var agent = CreateAgent(repo, llm, build, WithCheck());
            var observer = new Recorder();

            var result = await agent.RunAsync("write the workflow", observer, CancellationToken.None);

            Assert.Equal((AgentStopReason.Completed, "Fixed the port."), (result.Reason, result.FinalText));
            Assert.Equal(0, build.Runs); // a workflow is not a build input
            Assert.Equal(2, observer.Calls.Count(c => c == "check workflows (automatic check)"));

            var feedback = llm.Requests[2].Messages.Last();
            Assert.Equal(Roles.User, feedback.Role);
            Assert.StartsWith("[automatic check] You changed flow.workflow, so the check \"workflows\" (build.checks) ran automatically and failed:\nworkflows failed: exit code 2", feedback.Content);
            Assert.Contains("flow.workflow: node 'check' has no port 'yes' (ports: true, false)", feedback.Content);
            Assert.EndsWith("leave it and say so in your reply.", feedback.Content);

            // The model is told what runs on the files it writes.
            Assert.Contains("Automatic check \"workflows\": after a request that changes *.workflow, NexaCoder runs \".\\check.cmd\"", llm.Requests[0].Messages[0].Content);
        }

        [Fact]
        public async Task The_build_and_a_check_that_fail_together_come_back_in_one_message()
        {
            using var repo = RepoWithChecker();
            var build = new FakeBuildTool().Then(CheckOutcome.Failed);
            var config = WithCheck();
            config.Build.MaxFixAttempts = 0;
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "a + b", new_string = "a + c" })
                .ThenCall("write", new { path = "flow.workflow", content = "check.yes -> done\n" })
                .ThenAnswer("Done.")
                .ThenAnswer("Both still fail.");
            var agent = CreateAgent(repo, llm, build, config);

            var result = await agent.RunAsync("change both", new Recorder(), CancellationToken.None);

            Assert.Equal(AgentStopReason.CheckFailed, result.Reason);
            var failure = llm.Requests.Last().Messages.First(m => m.Content?.StartsWith("[automatic check]", StringComparison.Ordinal) == true).Content!;
            Assert.StartsWith("[automatic check] You changed code, so the build ran automatically and failed:", failure);
            Assert.Contains("\n\n[automatic check] You changed flow.workflow, so the check \"workflows\"", failure);
            Assert.Equal(1, Regex.Matches(failure, "Fix the problems your change caused").Count);
        }

        [Fact]
        public async Task Checks_run_only_for_the_files_they_cover_and_not_when_verify_is_off()
        {
            using var repo = RepoWithChecker();
            var llm = new ScriptedLlm()
                .ThenCall("write", new { path = "notes/flow.txt", content = "check.yes\n" })
                .ThenCall("write", new { path = "flow.workflow.bak", content = "check.yes\n" })
                .ThenAnswer("Wrote notes.");
            var observer = new Recorder();
            await CreateAgent(repo, llm, new FakeBuildTool(), WithCheck()).RunAsync("notes", observer, CancellationToken.None);
            Assert.DoesNotContain(observer.Calls, c => c.StartsWith("check ", StringComparison.Ordinal));

            var off = WithCheck();
            off.Build.Verify = "off";
            llm = new ScriptedLlm()
                .ThenCall("write", new { path = "flow.workflow", content = "check.yes -> done\n" })
                .ThenAnswer("Wrote the workflow.");
            observer = new Recorder();
            var result = await CreateAgent(repo, llm, new FakeBuildTool(), off).RunAsync("workflow", observer, CancellationToken.None);
            Assert.Equal((AgentStopReason.Completed, "Wrote the workflow."), (result.Reason, result.FinalText));
            Assert.Empty(observer.Calls.Where(c => c.StartsWith("check ", StringComparison.Ordinal)));
            Assert.DoesNotContain("Automatic check", llm.Requests[0].Messages[0].Content);
        }

        [Fact]
        public async Task A_check_whose_program_is_missing_is_reported_once_and_switched_off()
        {
            using var repo = RepoWithChecker();
            var llm = new ScriptedLlm()
                .ThenCall("write", new { path = "flow.workflow", content = "check.yes -> done\n" })
                .ThenAnswer("Wrote it.")
                .ThenCall("write", new { path = "other.workflow", content = "a.true -> b\n" })
                .ThenAnswer("Wrote another.");
            var agent = CreateAgent(repo, llm, new FakeBuildTool(), WithCheck("no-such-checker-5f2c.exe --check", "emulator"));
            var observer = new Recorder();

            var result = await agent.RunAsync("one", observer, CancellationToken.None);
            Assert.Equal((AgentStopReason.Completed, "Wrote it."), (result.Reason, result.FinalText));
            result = await agent.RunAsync("two", observer, CancellationToken.None);
            Assert.Equal((AgentStopReason.Completed, "Wrote another."), (result.Reason, result.FinalText));

            Assert.Equal(1, observer.Calls.Count(c => c == "check emulator (automatic check)"));
            var notice = Assert.Single(observer.Notices, n => n.StartsWith("Automatic check skipped:", StringComparison.Ordinal));
            Assert.Contains("emulator: the program \"no-such-checker-5f2c.exe\" was not found (build.checks command: no-such-checker-5f2c.exe --check).", notice);
            Assert.EndsWith("(off for this session)", notice);
        }

        [Fact]
        public async Task A_check_that_a_rule_refuses_does_not_run_and_is_not_asked_again()
        {
            using var repo = RepoWithChecker();
            var config = WithCheck();
            var context = repo.Context(config: config, rules: new[] { new PermissionRule("build", "**/check.cmd", PermissionEffect.Deny) });
            var tools = new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new WriteTool()).Add(new FakeBuildTool());
            var llm = new ScriptedLlm()
                .ThenCall("write", new { path = "flow.workflow", content = "check.yes -> done\n" })
                .ThenAnswer("Wrote it.")
                .ThenCall("write", new { path = "other.workflow", content = "check.yes -> done\n" })
                .ThenAnswer("Wrote another.");
            var agent = new CodingAgent(llm, tools, context, new SystemPromptBuilder(repo.Root, config, ""));
            var observer = new Recorder();

            await agent.RunAsync("one", observer, CancellationToken.None);
            var result = await agent.RunAsync("two", observer, CancellationToken.None);

            Assert.Equal((AgentStopReason.Completed, "Wrote another."), (result.Reason, result.FinalText));
            Assert.Equal(1, observer.Calls.Count(c => c.StartsWith("check ", StringComparison.Ordinal)));
            Assert.Contains(observer.Notices, n => n.StartsWith("The automatic check workflows did not run, and is off for this session:", StringComparison.Ordinal));
        }

        [Fact]
        public void Check_patterns_match_paths_from_the_root_or_file_names_anywhere()
        {
            using var repo = new TempRepo();
            var check = new FileCheck { Command = "x", Files = { "*.workflow", "config/emulator.yaml", "./flows/**/*.expect.yaml", "  " } };
            var changed = new[] { "a/b/x.workflow", "config/emulator.yaml", "other/emulator.yaml", "flows/q/r.expect.yaml", "flows/r.yaml" }
                .Select(repo.Path_)
                .Concat(new[] { System.IO.Path.Combine(System.IO.Path.GetTempPath(), "outside.workflow") });

            Assert.Equal(new[] { "a/b/x.workflow", "config/emulator.yaml", "flows/q/r.expect.yaml" }, FileChecks.Covered(check, repo.Root, changed));

            var build = new BuildOptions();
            build.Checks.Add(check);
            build.Checks.Add(new FileCheck { Command = "  ", Files = { "*.yaml" } });
            build.Checks.Add(new FileCheck { Command = "y" });
            build.Checks.Add(null!);
            Assert.Same(check, Assert.Single(FileChecks.Usable(build)));
            Assert.Equal("x", FileChecks.NameOf(check));
        }

        [Fact]
        public void A_missing_check_program_is_found_out_before_it_runs()
        {
            using var repo = RepoWithChecker();
            Assert.Null(FileChecks.MissingProgram(@".\check.cmd --strict", repo.Root));
            Assert.Null(FileChecks.MissingProgram("cmd /c exit 1", repo.Root)); // on PATH, with PATHEXT
            Assert.Null(FileChecks.MissingProgram("echo checked & exit /b 0", repo.Root)); // built into cmd.exe
            Assert.Null(FileChecks.MissingProgram(@"%TOOLS%\emu.exe --check", repo.Root)); // cannot be told
            Assert.Equal(@".\missing.cmd", FileChecks.MissingProgram(@".\missing.cmd", repo.Root));
            Assert.Equal(@"C:\No Such Folder 5f2c\emu.exe", FileChecks.MissingProgram(@"""C:\No Such Folder 5f2c\emu.exe"" emulator.yaml --check", repo.Root));
            Assert.Equal("no-such-checker-5f2c", FileChecks.MissingProgram("no-such-checker-5f2c --check", repo.Root));
        }

        [Fact]
        public void Checks_are_read_from_nexacoder_json()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.json", "{ \"build\": { \"checks\": [ { \"name\": \"emulator\", \"files\": [\"*.workflow\", \"emulator.yaml\"], \"command\": \"emu.exe emulator.yaml --check --strict\", \"timeoutSeconds\": 60 } ] } }");

            var config = NexaConfig.Load(repo.Root);

            var check = Assert.Single(config.Build.Checks);
            Assert.Equal("emulator", check.Name);
            Assert.Equal("emu.exe emulator.yaml --check --strict", check.Command);
            Assert.Equal(60, check.TimeoutSeconds);
            Assert.Equal(new[] { "*.workflow", "emulator.yaml" }, check.Files);
        }

        [Fact]
        public void Build_inputs_are_code_and_project_files()
        {
            Assert.True(VerificationState.IsBuildInput(@"C:\r\src\A.cs"));
            Assert.True(VerificationState.IsBuildInput(@"C:\r\src\App.csproj"));
            Assert.True(VerificationState.IsBuildInput(@"C:\r\Directory.Build.props"));
            Assert.True(VerificationState.IsBuildInput(@"C:\r\global.json"));
            Assert.False(VerificationState.IsBuildInput(@"C:\r\README.md"));
            Assert.True(VerificationState.IsBuildInput(@"C:\r\appsettings.json"));
            Assert.True(VerificationState.IsBuildInput(@"C:\r\.github\workflows\ci.yml"));
        }
    }
}
