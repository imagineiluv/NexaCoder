using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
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
    /// <summary>What a model gets by its size: rules, tools and room for the reply.</summary>
    public class ModelProfileTests
    {
        [Theory]
        [InlineData("qwen3-8b", "auto", "small")]
        [InlineData("Qwen/Qwen2.5-Coder-14B-Instruct-AWQ", "auto", "small")]
        [InlineData("qwen2.5-coder:7b-instruct-q4_K_M", "auto", "small")]
        [InlineData("gemma-3n-e4b-it", "auto", "small")]
        [InlineData("gpt-oss-20b", "auto", "gpt-oss")]
        [InlineData("openai/gpt-oss-120b", "auto", "full")]
        [InlineData("openai/gpt-oss-20b", "full", "full")]
        [InlineData("Qwen3-Coder-30B-A3B-Instruct", "auto", "full")]
        [InlineData("mixtral-8x7b", "auto", "full")]
        [InlineData("some-model-4bit", "auto", "full")]
        [InlineData("local", "auto", "full")]
        [InlineData("local", " Small ", "small")]
        [InlineData("qwen3-8b", "full", "full")]
        public void The_profile_follows_the_size_in_the_name_unless_set(string model, string setting, string expected)
        {
            var config = new NexaConfig();
            config.Llm.Model = model;
            config.Agent.Profile = setting;
            Assert.Equal(expected, ModelProfile.For(config).Name);
        }

        [Fact]
        public void The_small_profile_has_short_rules_and_an_example()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            var full = new SystemPromptBuilder(repo.Root, config, "the project").Build(AgentMode.Plan, new ToolDefinition[0]);
            config.Agent.Profile = "small";
            var small = new SystemPromptBuilder(repo.Root, config, "the project").Build(AgentMode.Plan, new ToolDefinition[0]);

            Assert.DoesNotContain("# Example", full);
            Assert.Contains("# Example", small);
            Assert.Contains("# Mode: PLAN", small);
            Assert.EndsWith("the project", small);
            Assert.Contains("call the tools for all of them in one reply", full);
            Assert.Contains("read them all in one reply", small);
            Assert.True(TokenEstimator.Estimate(small) < TokenEstimator.Estimate(full));
        }

        /// <summary>A small model looks for the names it finds in the rules, whatever the request is about.</summary>
        [Fact]
        public void Rules_and_tool_descriptions_name_no_type_that_could_be_taken_for_the_users()
        {
            using var repo = new TempRepo();
            var tools = StandardTools.Create().Definitions(AgentMode.Build);
            foreach (var profile in new[] { "full", "small" })
            {
                var config = new NexaConfig();
                config.Agent.Profile = profile;
                var text = new SystemPromptBuilder(repo.Root, config, "").Build(AgentMode.Build, tools) +
                           string.Join("\n", tools.Select(t => t.Description + "\n" + t.Parameters.ToJsonString()));
                Assert.Contains("Type.Member", text);
                Assert.DoesNotMatch("Order|Submit|Customer|Invoice", text);
            }
        }

        /// <summary>In a window of 8k the full texts of the tools left 2,700 tokens for the whole conversation.</summary>
        [Fact]
        public void A_small_window_gets_the_tools_in_fewer_words()
        {
            var full = StandardTools.Create().Definitions(AgentMode.Build);
            var config = new NexaConfig();
            Assert.Same(full, ShortTools.Fit(full, config));

            config.Llm.ContextWindow = 8192;
            var small = ShortTools.Fit(full, config);
            Assert.True(TokenEstimator.Estimate(small) < TokenEstimator.Estimate(full) * 0.6, $"{TokenEstimator.Estimate(small)} of {TokenEstimator.Estimate(full)}");
            Assert.Equal(full.Select(t => t.Name), small.Select(t => t.Name));
            Assert.Equal(TokenEstimator.Estimate(small), TokenEstimator.Estimate(ShortTools.Fit(full, config)));

            foreach (var (tool, before) in small.Zip(full, (a, b) => (a, b)))
            {
                // What must be given is still there, and every parameter has the type the tool reads.
                var properties = (JsonObject)tool.Parameters["properties"]!;
                Assert.All(Schema.Required(before.Parameters), r => Assert.NotNull(properties[r]));
                Assert.Equal(Schema.Required(before.Parameters), Schema.Required(tool.Parameters));
                foreach (var p in properties) Assert.Equal(before.Parameters["properties"]![p.Key]!["type"]!.ToString(), p.Value!["type"]!.ToString());
            }

            config.Agent.ShortTools = "off";
            Assert.Same(full, ShortTools.Fit(full, config));
            config.Llm.ContextWindow = 32768;
            config.Agent.ShortTools = "on";
            Assert.NotSame(full, ShortTools.Fit(full, config));
        }

        [Fact]
        public void Mac_mini_short_read_definition_keeps_table_paging_and_validation_arguments()
        {
            var config = new NexaConfig(); config.Llm.ContextWindow = 7936;
            var full = StandardTools.Create().Definitions(AgentMode.Build);
            var ordinary = ShortTools.Fit(full, config);
            Assert.Null(ordinary.Single(t => t.Name == "read").Parameters["properties"]!["view"]);
            var shortened = ShortTools.Fit(full, config, tableRead: true);
            var read = shortened.Single(t => t.Name == "read");
            foreach (string name in new[] { "view", "sourceRevision", "headerRow", "profileJson", "scenario", "mode", "participants" })
                Assert.NotNull(read.Parameters["properties"]![name]);
            Assert.Contains("table", read.Description);
            Assert.True(TokenEstimator.Estimate(shortened) < TokenEstimator.Estimate(full) * 0.6);
        }

        [Theory]
        [InlineData("Read input.tsv")]
        [InlineData("엑셀 시나리오를 분석해줘")]
        [InlineData("Analyze ClipboardTable abcdef")]
        public async Task Table_requests_offer_expanded_short_schema_before_any_tool_call(string prompt)
        {
            using var repo = new TempRepo();
            var config = new NexaConfig(); config.Llm.ContextWindow = 7936; config.Agent.SelfReview = false;
            var llm = new ScriptedLlm().ThenAnswer("Done.");
            var agent = new CodingAgent(llm, StandardTools.Create(), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));
            await agent.RunAsync(prompt, NullAgentObserver.Instance, CancellationToken.None);
            var read = llm.Requests[0].Tools.Single(t => t.Name == "read");
            Assert.NotNull(read.Parameters["properties"]!["sourceRevision"]);
        }

        [Theory]
        [InlineData("read")]
        [InlineData("read_file")]
        [InlineData("open")]
        [InlineData("cat")]
        [InlineData("view")]
        [InlineData("Read")]
        [InlineData("READ_FILE")]
        public async Task Unknown_table_read_expands_schema_on_result_and_not_the_next_unrelated_turn(string toolName)
        {
            using var repo = new TempRepo();
            repo.Write("input.txt", string.Concat(Enumerable.Range(1, 166).Select(i => "item" + i + new string('\t', 41) + "\n")));
            var config = new NexaConfig(); config.Llm.ContextWindow = 7936; config.Agent.SelfReview = false; config.Build.Verify = "off";
            var llm = new ScriptedLlm().ThenCall(toolName, new { path = "input.txt" }).ThenAnswer("Done.").ThenAnswer("Done.");
            var agent = new CodingAgent(llm, StandardTools.Create(), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));
            await agent.RunAsync("Inspect input.txt.", NullAgentObserver.Instance, CancellationToken.None);
            var first = llm.Requests[0].Tools.Single(t => t.Name == "read");
            Assert.Null(first.Parameters["properties"]!["view"]);
            var after = llm.Requests[1];
            Assert.Contains(after.Messages, m => (m.Content ?? "").Contains("logical TSV rows"));
            Assert.NotNull(after.Tools.Single(t => t.Name == "read").Parameters["properties"]!["sourceRevision"]);
            int nextTurn = llm.Requests.Count;
            await agent.RunAsync("Inspect README.md.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Null(llm.Requests[nextTurn].Tools.Single(t => t.Name == "read").Parameters["properties"]!["view"]);
        }

        [Fact]
        public void Short_texts_know_every_parameter_they_name_and_leave_other_tools_alone()
        {
            var other = new ToolDefinition("mcp_find", "Finds.", Schema.Object(("query", Schema.String("What."), true)));
            Assert.Same(other, ShortTools.Shorten(other));

            // The list inside todo_write keeps its shape; only the texts go.
            var todo = ShortTools.Shorten(new ToolDefinition("todo_write", "Long.", new TodoWriteTool(new AgentSession()).Parameters));
            var item = todo.Parameters["properties"]!["todos"]!["items"]!["properties"]!;
            Assert.Equal("completed", item["status"]!["enum"]![2]!.ToString());
            Assert.Null(item["status"]!["description"]);
            Assert.NotNull(item["content"]);
        }

        [Fact]
        public void A_small_window_gets_every_project_without_what_it_refers_to()
        {
            using var repo = new TempRepo();
            for (int i = 0; i < 8; i++)
            {
                repo.Write($"src/Part{i}/Part{i}.csproj", "<Project><ItemGroup><ProjectReference Include=\"..\\Shared.Things\\Shared.Things.csproj\" /><ProjectReference Include=\"..\\Other.Things\\Other.Things.csproj\" /></ItemGroup></Project>");
            }

            var walker = repo.Context().Walker;
            Assert.Contains("refs: Shared.Things", ProjectScanner.BuildProjectMap(repo.Root, walker));
            var small = ProjectScanner.BuildProjectMap(repo.Root, walker, 400);
            Assert.DoesNotContain("refs:", small);
            Assert.Contains("Part0.csproj", small);
            Assert.Contains("Part7.csproj", small);
        }

        [Fact]
        public void A_small_model_gets_a_smaller_context_and_can_have_the_router_alone()
        {
            var config = new NexaConfig();
            Assert.Equal(0.8, ModelProfile.For(config).PruneThreshold);
            config.Agent.Router.Enabled = config.Agent.Router.SmallModelsOnly = true;
            Assert.False(RouterOptions.IsOn(config));
            config.Llm.Model = "qwen3-8b";
            Assert.True(RouterOptions.IsOn(config));
            Assert.Equal(0.5, ModelProfile.For(config).PruneThreshold);
            config.Agent.Router.Enabled = false;
            Assert.False(RouterOptions.IsOn(config));
        }

        [Theory]
        [InlineData("edit", "several small edits")]
        [InlineData("symbol", "with the complete new member")]
        [InlineData("write", "write it as a whole")]
        public void The_edit_style_replaces_one_rule(string style, string expected)
        {
            using var repo = new TempRepo();
            foreach (var profile in new[] { "full", "small" })
            {
                var config = new NexaConfig();
                config.Agent.Profile = profile;
                var normal = new SystemPromptBuilder(repo.Root, config, "").Build(AgentMode.Build, new ToolDefinition[0]);
                Assert.Contains("To rewrite a whole C# method", normal);
                config.Agent.EditStyle = style;
                var changed = new SystemPromptBuilder(repo.Root, config, "").Build(AgentMode.Build, new ToolDefinition[0]);
                Assert.Contains(expected, changed);
                Assert.DoesNotContain("To rewrite a whole C# method", changed);
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task Adaptive_thinking_is_for_the_first_step_and_after_an_error()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "a\n");
            var config = new NexaConfig();
            config.Agent.Thinking = "adaptive";
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "a.txt" }).ThenCall("read", new { path = "none.txt" }).ThenCall("glob", new { pattern = "*" }).ThenAnswer("Let me check it.").ThenAnswer("done");
            var agent = new CodingAgent(llm, StandardTools.Create(), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));
            await agent.RunAsync("go", NullAgentObserver.Instance, System.Threading.CancellationToken.None);
            Assert.Equal(new[] { false, true, false, true, false }, llm.Requests.Select(r => r.ThinkLess));
        }

        [Fact]
        public void Says_what_comes_next_after_edits_and_failed_checks()
        {
            using var repo = new TempRepo();
            repo.Write("src/A.cs", "class A { }\n");
            var context = repo.Context();
            var next = new NextStep(context);
            var edited = ToolResult.Ok("Edited src/A.cs (+1 -1 lines).");
            Assert.Null(next.After("edit", "src/A.cs", ToolResult.Ok("Edited.\nWARNING: this change adds compile errors")));
            Assert.Null(next.After("edit", "notes.md", edited));
            Assert.Contains("call build", next.After("edit", "src/A.cs", edited));
            Assert.Null(next.After("edit", "src/A.cs", edited)); // once for all edits of a change

            void Checked(CheckReport report) => context.Verification.Record(new CheckJob { IsDefaultTarget = true }, report, 0);
            Checked(new CheckReport(CheckOutcome.Failed, "") { Diagnostics = new[]
            {
                new BuildDiagnostic("error", "CS0103", "x", repo.Path_("src/B.cs"), 42, 1, null, null),
                new BuildDiagnostic("error", "CS0103", "y", repo.Path_("src/A.cs"), 3, 1, null, null),
            } });
            Assert.Contains("read src/B.cs with offset 32 and limit 30", next.After("build", null, ToolResult.Error("failed")));
            Assert.Null(next.After("build", null, ToolResult.Error("Not allowed."))); // did not run

            var tests = new TestRunSummary { Failed = 1 };
            tests.Failures.Add(new TestCaseResult("T", "Failed", "m", "   위치: Xunit.Assert.Equal() 파일 /_/src/Asserts.cs:줄 9\r\n   위치: T.M() 파일 " + repo.Path_("tests/T.cs") + ":줄 5\r\n", null));
            Checked(new CheckReport(CheckOutcome.Failed, "") { Tests = tests });
            Assert.Contains("read tests/T.cs with offset 1 and limit 30", next.After("test", null, ToolResult.Error("failed")));
            Checked(new CheckReport(CheckOutcome.Passed, ""));
            Assert.Null(next.After("build", null, ToolResult.Ok("Build succeeded")));
        }

        /// <summary>A build passes with a test that fails: after a change of a test file, test is what comes next, each time.</summary>
        [Fact]
        public void Tests_that_did_not_run_come_next_after_a_build()
        {
            using var repo = new TempRepo();
            repo.Write("src/A.cs", "class A { }\n");
            repo.Write("tests/ATests.cs", "class ATests { }\n");
            var context = repo.Context();
            context.Backups.CurrentTurn = 1;
            var next = new NextStep(context);
            void Change(string file)
            {
                context.Backups.Save(repo.Path_(file));
                repo.Write(file, "class Changed { }\n");
            }

            void Checked(bool test) => context.Verification.Record(new CheckJob { IsDefaultTarget = true, IsTest = test }, new CheckReport(CheckOutcome.Passed, ""), context.Backups.Version);

            Change("src/A.cs");
            Checked(test: false);
            Assert.StartsWith("[next] If the change can break something, call test", next.After("build", null, ToolResult.Ok("Build succeeded")));

            Change("tests/ATests.cs");
            Assert.EndsWith("call test with filter \"related\" (it builds first).", next.After("write", repo.Path_("tests/ATests.cs"), ToolResult.Ok("Edited.")));
            Checked(test: false);
            Assert.StartsWith("[next] The tests in tests/ATests.cs did not run yet", next.After("build", null, ToolResult.Ok("Build succeeded")));

            Checked(test: true);
            Assert.Null(next.After("test", null, ToolResult.Ok("Tests passed")));
            Checked(test: false);
            Assert.Null(next.After("build", null, ToolResult.Ok("Build succeeded")));
        }

        [Fact]
        public void Failed_test_hint_prioritizes_shared_production_frames_over_first_test_and_deduplicates()
        {
            using var repo = new TempRepo();
            repo.Write("src/Shared.cs", "class Shared { }\n");
            repo.Write("src/First.cs", "class First { }\n");
            repo.Write("tests/FailureTests.cs", "class FailureTests { }\n");
            var context = repo.Context();
            var run = new TestRunSummary { Failed = 2 };
            string Frame(string path, int line) => $"   at Work.Run() in {repo.Path_(path)}:line {line}\r\n";
            run.Failures.Add(new TestCaseResult("FailureTests.A", "Failed", "failure", Frame("src/First.cs", 15) + Frame("src/Shared.cs", 40) + Frame("src/Shared.cs", 40) + Frame("tests/FailureTests.cs", 50), null));
            run.Failures.Add(new TestCaseResult("FailureTests.B", "Failed", "failure", Frame("src/Shared.cs", 40) + Frame("tests/FailureTests.cs", 80), null));
            context.Verification.Record(new CheckJob { IsDefaultTarget = true, IsTest = true }, new CheckReport(CheckOutcome.Failed, "") { Tests = run }, 0);
            var hint = new NextStep(context).Failure()!;
            Assert.Contains("Shared stack evidence", hint);
            Assert.Contains("src/Shared.cs:40 (2 failed tests)", hint);
            Assert.Contains("not proof of the cause", hint);
            Assert.DoesNotContain("3 failed tests", hint);
            Assert.Contains("read src/Shared.cs with offset 30", hint);
        }

        [Fact]
        public void Failed_test_hint_skips_malformed_and_restricted_frames_without_losing_valid_evidence()
        {
            using var repo = new TempRepo();
            repo.Write("src/Private.cs", "class ForbiddenSentinel { }\n");
            repo.Write("src/Allowed.cs", "class Allowed { }\n");
            var context = repo.Context(rules: new[] { new PermissionRule("read", "src/Private.cs", PermissionEffect.Deny) });
            var run = new TestRunSummary { Failed = 1 };
            run.Failures.Add(new TestCaseResult("FailureTests.A", "Failed", "failure",
                $"   at Work.Run() in {repo.Path_("src/Allowed.cs")}:line 99999999999999999999\r\n   at Work.Run() in {repo.Path_("src/Private.cs")}:line 4\r\n   at Work.Run() in {repo.Path_("src/Allowed.cs")}:line 10\r\n", null));
            context.Verification.Record(new CheckJob { IsDefaultTarget = true, IsTest = true }, new CheckReport(CheckOutcome.Failed, "") { Tests = run }, 0);
            var hint = new NextStep(context).Failure()!;
            Assert.Contains("read src/Allowed.cs", hint);
            Assert.DoesNotContain("Private.cs", hint);
            Assert.DoesNotContain("ForbiddenSentinel", hint);
        }

        [Theory]
        [InlineData("New_test", "System.ArgumentOutOfRangeException : Out of range.", 5, true)]
        [InlineData("New_test(size: 1)", "Test method threw exception:\nSystem.ArgumentOutOfRangeException: Out of range.", 6, true)] // the statement after the throw
        [InlineData("Old_test", "System.ArgumentOutOfRangeException : Out of range.", 5, false)]
        [InlineData("New_test", "System.NullReferenceException : Object reference not set.", 5, false)]
        [InlineData("New_test", "System.ArgumentOutOfRangeException : Out of range.", 10, false)] // a throw of this request
        public void A_new_test_that_calls_old_code_in_a_way_it_refuses_is_the_one_to_change(string name, string message, int line, bool testIsWrong)
        {
            const string shelf = "class Shelf\n{\n    public void Add(int count)\n    {\n        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));\n        _count += count;\n    }\n";
            const string tests = "class ShelfTests\n{\n    void Old_test() => new Shelf().Add(1);\n";
            using var repo = new TempRepo();
            repo.Write("src/Shelf.cs", shelf + "}\n");
            repo.Write("tests/ShelfTests.cs", tests + "}\n");
            var context = repo.Context();
            context.Backups.CurrentTurn = 2;
            foreach (var (file, text) in new[]
            {
                ("src/Shelf.cs", shelf + "\n    public void Take(int count)\n    {\n        if (count < 0) throw new ArgumentOutOfRangeException(\"count\");\n    }\n}\n"),
                ("tests/ShelfTests.cs", tests + "    void New_test() => new Shelf().Add(0);\n}\n"),
            })
            {
                context.Backups.Save(repo.Path_(file));
                repo.Write(file, text);
            }

            var next = new NextStep(context);
            var run = new TestRunSummary { Failed = 1 };
            run.Failures.Add(new TestCaseResult("Shop.ShelfTests." + name, "Failed", message,
                $"   at Shelf.Add(Int32 count) in {repo.Path_("src/Shelf.cs")}:line {line}\r\n   at ShelfTests.New_test() in {repo.Path_("tests/ShelfTests.cs")}:line 4\r\n", null));
            context.Verification.Record(new CheckJob { IsDefaultTarget = true, IsTest = true }, new CheckReport(CheckOutcome.Failed, "") { Tests = run }, context.Backups.Version);
            var hint = next.After("test", null, ToolResult.Error("failed"))!;

            Assert.Equal(!testIsWrong, hint.Contains("then read the code it calls and fix that code"));
            if (!testIsWrong) return;
            Assert.Contains("The test New_test is new, and src/Shelf.cs refused its call on purpose", hint);
            Assert.Contains("line 5, `if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));`", hint);
            Assert.Contains("change line 4 of tests/ShelfTests.cs, `void New_test() => new Shelf().Add(0);`", hint);
        }

        [Theory]
        [InlineData("New_test", true)]
        [InlineData("Old_test", false)]
        public void A_new_test_can_expect_the_wrong_value(string name, bool isNew)
        {
            using var repo = new TempRepo();
            repo.Write("tests/ShelfTests.cs", "class ShelfTests\n{\n    void Old_test() { }\n}\n");
            var context = repo.Context();
            context.Backups.CurrentTurn = 1;
            context.Backups.Save(repo.Path_("tests/ShelfTests.cs"));
            repo.Write("tests/ShelfTests.cs", "class ShelfTests\n{\n    void Old_test() { }\n    void New_test() { Assert.Equal(3, 2); }\n}\n");

            var next = new NextStep(context);
            var run = new TestRunSummary { Failed = 1 };
            run.Failures.Add(new TestCaseResult("Shop.ShelfTests." + name, "Failed", "Assert.Equal() Failure", $"   at ShelfTests.{name}() in {repo.Path_("tests/ShelfTests.cs")}:line 4\r\n", null));
            context.Verification.Record(new CheckJob { IsDefaultTarget = true, IsTest = true }, new CheckReport(CheckOutcome.Failed, "") { Tests = run }, context.Backups.Version);
            var hint = next.After("test", null, ToolResult.Error("failed"))!;

            Assert.Contains("read tests/ShelfTests.cs with offset 1 and limit 30", hint);
            Assert.Equal(isNew, hint.Contains("The test New_test is new, so it can be wrong itself"));
            Assert.Null(next.AfterCheck()); // said once
            Assert.Equal(hint, next.Failure());
            Assert.Equal(!isNew, hint.Contains("Change the test only if the request changes what it expects."));
        }

        [Theory]
        [InlineData("New_test", null, "src/Shelf.cs", true)]
        [InlineData("New_test", "Old_test", "src/Shelf.cs", false)] // an older test fails too: the code can be wrong
        [InlineData("New_test", null, "tests/ShelfTests.cs", false)]
        public void Code_that_the_model_keeps_as_it_is_leaves_its_new_test_to_change(string failing, string? alsoFailing, string edited, bool said)
        {
            using var repo = new TempRepo();
            repo.Write("src/Shelf.cs", "class Shelf { }\n");
            repo.Write("tests/ShelfTests.cs", "class ShelfTests\n{\n    void Old_test() { }\n}\n");
            var context = repo.Context();
            context.Backups.CurrentTurn = 1;
            context.Backups.Save(repo.Path_("src/Shelf.cs"));
            context.Backups.Save(repo.Path_("tests/ShelfTests.cs"));
            repo.Write("tests/ShelfTests.cs", "class ShelfTests\n{\n    void Old_test() { }\n    void New_test() => Assert.Equal(108000, 120000);\n}\n");
            Assert.Null(NextStep.NewTestInstead(context, repo.Path_(edited))); // no run yet

            var run = new TestRunSummary { Failed = 1 };
            foreach (var name in new[] { failing, alsoFailing }.Where(n => n is not null))
            {
                run.Failures.Add(new TestCaseResult("Shop.ShelfTests." + name, "Failed", "Assert.Equal() Failure\r\nExpected: 108000\r\nActual:   120000",
                    $"   at ShelfTests.{name}() in {repo.Path_("tests/ShelfTests.cs")}:line {(name == "New_test" ? 4 : 3)}\r\n", null));
            }

            context.Verification.Record(new CheckJob { IsDefaultTarget = true, IsTest = true }, new CheckReport(CheckOutcome.Failed, "Tests FAILED") { Tests = run }, context.Backups.Version);

            var hint = NextStep.NewTestInstead(context, repo.Path_(edited));
            Assert.Equal(said, hint is not null);
            if (!said) return;
            Assert.StartsWith("You want this code to stay as it is. What fails is New_test, a test you wrote for this request, at line 4 of tests/ShelfTests.cs", hint);
            Assert.Contains("Assert.Equal() Failure Expected: 108000 Actual: 120000\nSo correct that test now", hint);
        }

        [Theory]
        [InlineData(true, "tests/ShelfTests.cs", true)]
        [InlineData(true, "src/Shelf.cs", false)] // the code was changed all the same: it can be wrong
        [InlineData(false, "tests/ShelfTests.cs", false)]
        public void A_new_test_is_corrected_when_the_code_stays_as_it_is(bool codeStays, string changed, bool testOnly)
        {
            using var repo = new TempRepo();
            repo.Write("src/Shelf.cs", "class Shelf { }\n");
            repo.Write("tests/ShelfTests.cs", "class ShelfTests\n{\n}\n");
            var context = repo.Context();
            context.CodeStays = codeStays;
            context.Backups.CurrentTurn = 1;
            context.Backups.Save(repo.Path_("tests/ShelfTests.cs"));
            if (changed == "src/Shelf.cs") context.Backups.Save(repo.Path_(changed));
            repo.Write("tests/ShelfTests.cs", "class ShelfTests\n{\n    void New_test() => Assert.Equal(3, new Shelf().Count);\n}\n");
            var run = new TestRunSummary { Failed = 1 };
            run.Failures.Add(new TestCaseResult("Shop.ShelfTests.New_test", "Failed", "Assert.Equal() Failure", $"   at ShelfTests.New_test() in {repo.Path_("tests/ShelfTests.cs")}:line 3\r\n", null));
            context.Verification.Record(new CheckJob { IsDefaultTarget = true, IsTest = true }, new CheckReport(CheckOutcome.Failed, "Tests FAILED") { Tests = run }, context.Backups.Version);

            const string Line = "line 3 of tests/ShelfTests.cs, `void New_test() => Assert.Equal(3, new Shelf().Count);`";
            var next = new NextStep(context);
            Assert.Equal(testOnly ? Line : null, next.LineToCorrect());
            Assert.Equal(testOnly, next.Failure()!.Contains("stays as it is: correct the test. Read tests/ShelfTests.cs with offset 1 and limit 30, and work out"));
            Assert.Equal(testOnly, next.Failure()!.Contains("what that code gives at " + Line));
            Assert.Equal(!testOnly, next.Failure()!.Contains("Otherwise fix the code it calls."));

            // The model reads the same lines again and again: it is told which line to change, then it can only change.
            var again = new ReadAgain(new System.Collections.Generic.List<ChatMessage>(), context, change: true);
            again.Ran(check: true);
            var notes = Enumerable.Range(0, 6).Select(_ => again.Refusal("grep", "x")).ToList();
            Assert.EndsWith("make the change at " + (testOnly ? Line : "the most likely place") + " now.", notes[2]);
            Assert.True(again.ChangeNow);
        }

        [Fact]
        public void A_filter_that_matches_no_test_says_nothing_about_the_code()
        {
            using var repo = new TempRepo();
            repo.Write("src/Shelf.cs", "class Shelf { }\n");
            var context = repo.Context();
            context.Backups.CurrentTurn = 1;
            context.Backups.Save(repo.Path_("src/Shelf.cs"));
            var tests = new CheckJob { IsDefaultTarget = true, IsTest = true };
            var none = new CheckReport(CheckOutcome.Failed, "No tests ran") { Tests = new TestRunSummary(), NoTestMatched = true };
            var state = context.Verification;

            state.Record(tests, none, context.Backups.Version);
            Assert.Null(state.Verified(context.Backups));
            Assert.Null(state.TestsFail(context.Backups));
            Assert.Equal(0, state.TestRunVersion);

            state.Record(tests, new CheckReport(CheckOutcome.Passed, "Tests passed") { Tests = new TestRunSummary { Passed = 2 } }, context.Backups.Version);
            state.Record(tests, none, context.Backups.Version);
            Assert.Equal("test", state.Verified(context.Backups));
            Assert.Equal("Tests passed", state.LastReport!.Text); // what a summary of the conversation says

            state.Record(tests, new CheckReport(CheckOutcome.Failed, "Tests FAILED") { Tests = new TestRunSummary { Failed = 1 } }, context.Backups.Version);
            state.Record(tests, none, context.Backups.Version);
            Assert.Equal("Tests FAILED", state.TestsFail(context.Backups)!.Text);
        }

        [Fact]
        public void Hidden_tools_are_not_offered_but_still_work()
        {
            var tools = StandardTools.Create().Hide(ModelProfile.Small.WithoutTools);

            Assert.DoesNotContain(tools.ForMode(AgentMode.Build), t => t.Name == "outline");
            Assert.DoesNotContain(tools.ForMode(AgentMode.Plan), t => t.Name is "outline" or "edit");
            Assert.Contains(tools.ForMode(AgentMode.Build), t => t.Name == "edit");
            Assert.Equal("outline", tools.Find("outline")!.Name);
        }
    }
}
