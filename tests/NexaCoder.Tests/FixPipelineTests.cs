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
using NexaCoder.Tools.CSharp;
using NexaCoder.Tools.Hosting;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>agent.pipeline: a bug fixed in steps NexaCoder takes.</summary>
    public class FixPipelineTests
    {
        const string Request = "OrderService의 합계가 잘못 나와요. 고쳐 주세요.";

        const string Service = "namespace Shop\n{\n    public class OrderService\n    {\n        readonly Stock _stock;\n\n        public int Total(int[] lines)\n        {\n            int total = 0;\n" +
                               "            for (int i = 1; i < lines.Length; i++) total += lines[i];\n            return total;\n        }\n    }\n}\n";

        static readonly string Right = Block("i = 1;", "i = 0;");

        /// <summary>build or test: what comes out depends on the code.</summary>
        sealed class Check : ITool
        {
            readonly Func<TempRepo, string?, string?> _problem;
            readonly TempRepo _repo;

            public Check(string name, TempRepo repo, Func<TempRepo, string?, string?> problem)
            {
                Name = name;
                _repo = repo;
                _problem = problem;
            }

            public string Name { get; }
            public string Description => "fake";
            public JsonObject Parameters { get; } = Schema.Object();
            public bool IsReadOnly => true;
            public List<string?> Filters { get; } = new();
            public Action<CheckReport, string?>? AlterReport { get; set; }
            public string Summarize(ToolArgs args) => Name;

            /// <summary>A problem is "CS..." for a build, the names of the failing tests for a test run.</summary>
            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
            {
                Filters.Add(args.GetString("filter"));
                var problem = _problem(_repo, args.GetString("filter"));
                var report = new CheckReport(problem is null ? CheckOutcome.Passed : problem == "none" ? CheckOutcome.Unavailable : CheckOutcome.Failed, problem ?? Name + " passed");
                if (Name == "test")
                {
                    report.Tests = new TestRunSummary();
                    int line = _repo.Read("tests/OrderServiceTests.cs").Split('\n').ToList().FindIndex(l => l.Contains("// fails here")) is >= 0 and var at ? at + 1 : 5;
                    if (problem is not null)
                    {
                        foreach (var name in problem.Split(' '))
                        {
                            var row = new TestCaseResult(name, "Failed", "Assert.Equal() Failure", $"   at X.Y() in {_repo.Path_("tests/OrderServiceTests.cs")}:line {line}", null) { Source = "tests/OrderTests.dll" };
                            report.Tests.Cases.Add(row);
                            report.Tests.Failures.Add(row);
                            report.Tests.Total++;
                            report.Tests.Failed++;
                        }
                    }
                    else if (args.GetString("filter") is { Length: > 0 } f && f.StartsWith("FullyQualifiedName=", StringComparison.Ordinal))
                    {
                        foreach (var filter in f.Split('|'))
                            report.Tests.Cases.Add(new TestCaseResult(filter.Substring("FullyQualifiedName=".Length), "Passed", null, null, null) { Source = "tests/OrderTests.dll" });
                        report.Tests.Total = report.Tests.Passed = report.Tests.Cases.Count;
                    }
                    else if (args.GetString("filter") is null)
                    {
                        report.Tests.Cases.Add(new TestCaseResult("Shop.Tests.OrderServiceTests.Independent", "Passed", null, null, null) { Source = "tests/OrderTests.dll" });
                        if (_repo.Read("tests/OrderServiceTests.cs").Contains("The_first_line_counts"))
                            report.Tests.Cases.Add(new TestCaseResult("Shop.Tests.OrderServiceTests.The_first_line_counts", "Passed", null, null, null) { Source = "tests/OrderTests.dll" });
                        report.Tests.Total = report.Tests.Passed = report.Tests.Cases.Count;
                    }
                }

                AlterReport?.Invoke(report, args.GetString("filter"));
                context.Verification.Record(new CheckJob { IsTest = Name == "test", Display = "fake", IsDefaultTarget = true, Filter = args.GetString("filter"), Tool = "dotnet" }, report, context.Backups.Version);
                return Task.FromResult(new ToolResult(report.Text, problem is not null));
            }
        }

        sealed class Setup : IDisposable
        {
            public Setup(ScriptedLlm llm, Func<TempRepo, string?, string?>? build = null, Func<TempRepo, string?, string?>? test = null, Action<NexaConfig>? set = null, bool large = false)
            {
                Repo.Write("src/OrderService.cs", large ? Service.Replace("            return total;", string.Concat(Enumerable.Repeat("            // what it does, in many words\n", 700)) + "            return total;") : Service);
                Repo.Write("src/Stock.cs", "namespace Shop\n{\n    public class Stock\n    {\n        public int Count;\n    }\n}\n");
                Repo.Write("tests/OrderServiceTests.cs", "namespace Shop.Tests\n{\n    public class OrderServiceTests\n    {\n        public void Adds() { }\n    }\n}\n");
                var config = new NexaConfig();
                config.Agent.SelfReview = false;
                config.Agent.Recipes = "on";
                set?.Invoke(config);
                Build = new Check("build", Repo, build ?? ((_, _) => null));
                Test = new Check("test", Repo, test ?? ((_, _) => null));
                var context = Repo.Context(config: config);
                var index = new SymbolIndex();
                Llm = llm;
                Agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new WriteTool()).Add(Build).Add(Test), context, new SystemPromptBuilder(Repo.Root, config, ""))
                {
                    Pipeline = new FixPipeline(context, new CodeMap(context, index), () => "Use tabs."),
                    Recipes = new Recipes(),
                };
            }

            public TempRepo Repo { get; } = new();
            public ScriptedLlm Llm { get; }
            public Check Build { get; }
            public Check Test { get; }
            public CodingAgent Agent { get; }
            public AgentStats Stats => Agent.Context.Stats;
            public IReadOnlyList<ChatMessage> History => Agent.Session.History;

            public Task<AgentRunResult> Run(string request = Request) => Agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            /// <summary>The last message of the n-th request to the model.</summary>
            public string Asked(int n) => Llm.Requests[n].Messages.Last().Content!;

            public string Tools => string.Join(" ", History.Where(m => m.ToolCalls is not null).SelectMany(m => m.ToolCalls!).Select(c => c.Name));

            public void Dispose() => Repo.Dispose();
        }

        sealed class Notices : NullAgentObserver
        {
            public List<string> All { get; } = new();
            public override void OnNotice(string message) => All.Add(message);
        }

        static string Block(string old, string now, string file = "src/OrderService.cs", string cause = "첫 줄을 건너뛰었습니다.") =>
            $"CAUSE: {cause}\nFILE: {file}\n<<<<<<< SEARCH\n            for (int {old} i < lines.Length; i++) total += lines[i];\n=======\n            for (int {now} i < lines.Length; i++) total += lines[i];\n>>>>>>> REPLACE\n";

        static ScriptedLlm Files(params string[] files) => new ScriptedLlm().ThenAnswer(new JsonObject { ["files"] = new JsonArray(files.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()) }.ToJsonString());

        [Fact]
        public async Task The_file_is_found_changed_and_checked_and_the_model_only_reports()
        {
            using var s = new Setup(Files("src/OrderService.cs").ThenAnswer(Right).ThenAnswer("고쳤습니다."));
            var result = await s.Run();

            Assert.Equal(("고쳤습니다.", 3, AgentStopReason.Completed), (result.FinalText, result.Steps, result.Reason));
            Assert.Contains("int i = 0;", s.Repo.Read("src/OrderService.cs"));

            // Narrow questions, without tools or conversation; the file the request names comes first.
            Assert.All(s.Llm.Requests.Take(2), r => Assert.True(r.Messages.Count == 2 && r.Tools.Count == 0));
            Assert.Contains("- src/OrderService.cs: class OrderService (Total)\n- src/Stock.cs", s.Asked(0).Replace("- tests/OrderServiceTests.cs: class OrderServiceTests\n", ""));
            Assert.Contains("Use tabs.", s.Asked(1));
            Assert.Contains("FILE: src/OrderService.cs\n```csharp\nnamespace Shop\n", s.Asked(1));

            // The conversation reads as if the model had done it; no recipe for work that is done.
            Assert.Equal("read edit build test", s.Tools);
            Assert.Equal(Request, s.History[0].Content);
            Assert.Equal("첫 줄을 건너뛰었습니다.", s.History[3].Content);
            Assert.Contains("[note] The change is made. The build and the selected related tests passed. But no test shows the bug, and they passed with it too", s.Asked(2));
            Assert.Equal(new string?[] { "related" }, s.Test.Filters);

            // Gemini refuses calls it did not make when they come after the last user message.
            Assert.Equal((Roles.User, MessageKind.Note), (s.Llm.Requests[2].Messages.Last().Role, s.Llm.Requests[2].Messages.Last().Kind));
            Assert.Equal((1, 1, 1), (s.Stats[AgentStats.PipelineStarted], s.Stats[AgentStats.PipelineFinished], s.Stats[AgentStats.PipelineTries]));

            s.Agent.Undo.UndoSince(1);
            Assert.Equal(Service, s.Repo.Read("src/OrderService.cs"));
        }

        [Fact]
        public async Task A_change_that_fails_is_taken_back_and_the_next_one_starts_from_the_original()
        {
            using var s = new Setup(Files("OrderService.cs").ThenAnswer(Block("i = 1;", "x = 0;")).ThenAnswer(Right).ThenAnswer("Done."),
                build: (r, _) => r.Read("src/OrderService.cs").Contains("x = 0") ? "error CS0103: i" : null);
            await s.Run();
            Assert.Contains("i = 0;", s.Repo.Read("src/OrderService.cs"));
            Assert.Contains("for (int i = 1;", s.Asked(2).Split(new[] { "The request:" }, StringSplitOptions.None)[0]);
            Assert.Contains("for (int x = 0;", s.Asked(2));
            Assert.Contains("The build failed:\nerror CS0103: i", s.Asked(2));

            // Only what worked is in the conversation, and /undo has one change to take back.
            Assert.Equal("read edit build test", s.Tools);
            Assert.Single(s.Agent.Context.Backups.Changes);
        }

        [Fact]
        public async Task What_it_cannot_fix_goes_on_as_usual_from_the_code_that_was_read()
        {
            var wrong = Block("i = 1;", "i = 2;");
            using var s = new Setup(Files("OrderService.cs").ThenAnswer(wrong).ThenAnswer("I would change the loop.").ThenAnswer(wrong).ThenAnswer(wrong).ThenAnswer("Which total?"), test: (r, _) => r.Read("src/OrderService.cs") == Service ? null : "Adds");
            var result = await s.Run();

            Assert.Equal(("Which total?", 6), (result.FinalText, result.Steps));
            Assert.Equal(Service, s.Repo.Read("src/OrderService.cs"));
            Assert.Empty(s.Agent.Context.Backups.Changes);
            Assert.Contains("not a change in the form asked for", s.Asked(3));
            Assert.Equal("read", s.Tools);
            var notes = s.History.Where(m => m.Kind == MessageKind.Note).Select(m => m.Content!).ToList();
            Assert.Contains("did not get it fixed", s.Asked(5));
            Assert.Contains(notes, n => n.Contains("did not get it fixed") && n.Contains("- src/OrderService.cs") && n.Contains("i = 2;"));
            Assert.Contains(notes, n => n.Contains("(bug)"));

            // The request, what was read, the note: the model can edit without reading again.
            Assert.Equal(new[] { Roles.User, Roles.Assistant, Roles.Tool, Roles.User, Roles.Assistant }, s.History.Skip(s.History.Count - 5).Select(m => m.Role));
            Assert.Equal(Request, s.History[s.History.Count - 5].Content);
            Assert.True(s.Agent.Context.Tracker.HasRead(s.Repo.Path_("src/OrderService.cs")));
            Assert.Equal(0, s.Stats[AgentStats.PipelineFinished]);
        }

        [Fact]
        public async Task An_answer_that_cannot_be_used_costs_no_try_unless_it_goes_on()
        {
            var same = Block("i = 1;", "i = 1;");
            var gone = Block("i = 7;", "i = 0;");
            var wrong = Block("i = 1;", "i = 2;");
            Func<TempRepo, string?, string?> test = (r, _) => r.Read("src/OrderService.cs").Contains("i = 2;") ? "Adds" : null;
            using (var s = new Setup(Files("src/OrderService.cs").ThenAnswer(same).ThenAnswer(gone).ThenAnswer(wrong).ThenAnswer(wrong).ThenAnswer(Right).ThenAnswer("Done."), test: test))
            {
                await s.Run();
                Assert.Contains("Your last answer could not be used; nothing was changed:", s.Asked(2));
                Assert.Contains("It puts back the lines it takes out", s.Asked(2));
                Assert.Contains("The change of src/OrderService.cs could not be made: ERROR:", s.Asked(3));
                Assert.DoesNotContain("It puts back the lines it takes out", s.Asked(3));
                Assert.DoesNotContain("could not be used", s.Asked(4));
                Assert.Contains("i = 0;", s.Repo.Read("src/OrderService.cs"));
                Assert.Equal((3, 1), (s.Stats[AgentStats.PipelineTries], s.Stats[AgentStats.PipelineFinished]));
            }

            using (var s = new Setup(Files("src/OrderService.cs").ThenAnswer(same).ThenAnswer(same).ThenAnswer(same).ThenAnswer(same).ThenAnswer(same).ThenAnswer("What now?")))
            {
                Assert.Equal(("What now?", 7), ((await s.Run()).FinalText, s.Llm.Requests.Count));
                Assert.Contains("did not get it fixed", s.Asked(6));
            }
        }

        [Fact]
        public async Task A_block_with_the_wrong_file_goes_where_its_lines_are()
        {
            using var s = new Setup(Files("src/OrderService.cs", "src/Stock.cs").ThenAnswer(Right.Replace("src/OrderService.cs", "src/Stock.cs") + Right).ThenAnswer("Done."));
            await s.Run();
            Assert.Contains("i = 0;", s.Repo.Read("src/OrderService.cs"));
            Assert.Equal("read read edit build test", s.Tools);
        }

        const string Refunds = "namespace Shop\n{\n    public class Refunds\n    {\n        readonly Stock _stock;\n\n        public void Cancel()\n        {\n            if (_stock.Count == 0) _stock.Due = 0;\n        }\n\n" +
                               "        public void Other() { }\n    }\n}\n";

        [Fact]
        public async Task After_a_wrong_change_the_code_that_sets_the_value_is_shown()
        {
            var fix = "CAUSE: Cancel keeps it.\nFILE: src/Refunds.cs\n<<<<<<< SEARCH\n            if (_stock.Count == 0) _stock.Due = 0;\n=======\n            _stock.Due = 0;\n>>>>>>> REPLACE\n";
            using var s = new Setup(Files("src/OrderService.cs").ThenAnswer(Block("i = 1;", "i = 2;", cause: "취소해도 `stock.Due`가 그대로입니다.")).ThenAnswer(fix).ThenAnswer("Done."),
                test: (r, _) => r.Read("src/OrderService.cs").Contains("i = 2;") ? "Adds" : null);
            s.Repo.Write("src/Stock.cs", "namespace Shop\n{\n    public class Stock\n    {\n        public int Count;\n        public int Due { get; set; }\n    }\n}\n");
            s.Repo.Write("src/Refunds.cs", Refunds);
            await s.Run();

            Assert.DoesNotContain("FILE: src/Refunds.cs", s.Asked(1));
            Assert.Contains("FILE: src/Refunds.cs (lines 5-10)", s.Asked(2));
            Assert.Contains("New in the code above: Refunds.Cancel (sets Due). Is the cause there?", s.Asked(2));
            Assert.Contains("            _stock.Due = 0;", s.Repo.Read("src/Refunds.cs"));
            Assert.Equal("read read edit build test", s.Tools);

            // The cause names nothing: then what the change names.
            using var other = new Setup(Files("src/OrderService.cs").ThenAnswer(Block("i = 1;", "i = 2 + _stock.Due;")).ThenAnswer(fix).ThenAnswer("Done."),
                test: (r, _) => r.Read("src/OrderService.cs").Contains("i = 2") ? "Adds" : null);
            other.Repo.Write("src/Stock.cs", s.Repo.Read("src/Stock.cs"));
            other.Repo.Write("src/Refunds.cs", Refunds);
            await other.Run();
            Assert.Contains("Refunds.Cancel (sets Due)", other.Asked(2));
        }

        [Fact]
        public async Task State_mutations_are_shown_before_the_first_reproducer()
        {
            const string reader = "class StatusReader { public bool IsLate(Stock stock) => stock.Due > 30; }";
            using var s = WithTests(Files("src/StatusReader.cs").ThenAnswer("NONE").ThenAnswer(
                "CAUSE: Boundary.\nFILE: src/StatusReader.cs\n<<<<<<< SEARCH\n" + reader + "\n=======\n" + reader.Replace("> 30", ">= 30") + "\n>>>>>>> REPLACE").ThenAnswer("Done."));
            s.Repo.Write("src/StatusReader.cs", reader);
            s.Repo.Write("src/Stock.cs", "class Stock { public int Due { get; set; } }");
            s.Repo.Write("src/Refunds.cs", Refunds.Replace("_stock.Count == 0", "_stock.Due == 0"));
            await s.Run("StatusReader reports the wrong status after cancelling an order. Fix it.");

            Assert.Contains("FILE: src/Refunds.cs", s.Asked(1));
            Assert.Contains("Refunds.Cancel (sets Due)", s.Asked(1));
            Assert.Contains("if (_stock.Due == 0) _stock.Due = 0;", s.Asked(1));
        }

        [Fact]
        public async Task Renaming_a_rejected_reproducer_does_not_run_the_same_test_again()
        {
            var passing = Showing.Replace("The_first_line_counts", "Something_else");
            using var s = WithTests(Files("src/OrderService.cs").ThenAnswer(passing)
                .ThenAnswer(passing.Replace("Something_else", "Same_behavior")).ThenAnswer(Right).ThenAnswer("Done."));
            await s.Run();
            Assert.Single(s.Test.Filters.Where(f => f?.StartsWith("FullyQualifiedName=", StringComparison.Ordinal) == true));
            Assert.Equal(Tests, s.Repo.Read(TestFile));
        }

        [Fact]
        public void What_sets_a_value_is_found()
        {
            using var repo = new TempRepo();
            repo.Write("src/Stock.cs", "class Stock\n{\n    public int Due { get; set; }\n    public int Made { get; set; }\n    public int Many { get; set; }\n    public int Count;\n    public Stock() { Due = 1; }\n}\n");
            repo.Write("src/A.cs", "class A\n{\n    void Set(Stock s) { s.Due ??= 2; s.Due = 3; }\n    void Up(Stock s) => s.Count++;\n    int Read(Stock s) => s.Due == 1 ? s.Count : 0;\n    Stock New() => new Stock { Due = 4, Made = 5 };\n" +
                                   string.Concat(Enumerable.Range(1, 7).Select(i => $"    void Many{i}(Stock s) {{ s.Many = {i}; }}\n")) + "}\n");
            repo.Write("tests/ATests.cs", "class ATests\n{\n    void T(Stock s) { s.Due = 9; }\n}\n");
            var context = repo.Context();
            var map = new CodeMap(context, new SymbolIndex());
            map.Files("Stock", Array.Empty<string>(), CancellationToken.None);

            // Not where it is only read, or given to a new object; not where it is set all over the place.
            string Found(params string[] names) => string.Join(" ", map.Setters(names, p => p.StartsWith("tests/", StringComparison.Ordinal)).Select(x => x.Name + ":" + x.Member.Name));
            Assert.Equal("Count:A.Up Due:A.Set", Found("Count", "Due", "Stock", "Many", "Nothing"));
            Assert.Equal("Made:A.New", Found("Made"));
        }

        [Fact]
        public async Task Failing_tests_the_request_is_about_run_first_and_show_the_way()
        {
            using var s = new Setup(Files("src/OrderService.cs").ThenAnswer(Right).ThenAnswer("Done."),
                test: (r, _) => r.Read("src/OrderService.cs") == Service ? "OrderServiceTests.Adds OrderServiceTests.Other" : "OrderServiceTests.Other");
            await s.Run("OrderServiceTests가 실패해요. 고쳐 주세요.");
            Assert.Equal(new string?[] { "OrderServiceTests", "FullyQualifiedName=OrderServiceTests.Adds|FullyQualifiedName=OrderServiceTests.Other", null }, s.Test.Filters);
            Assert.Contains("The tests, as they are now:\nOrderServiceTests.Adds", s.Asked(0));
            Assert.Contains("FILE: tests/OrderServiceTests.cs (lines 5-5)", s.Asked(1));

            // One of two fixed is a step forward; the model decides whether the other one matters.
            Assert.Contains("fewer tests fail than before. Still failing: OrderServiceTests.Other", s.Asked(2));
        }

        [Fact]
        public async Task Existing_failing_test_must_execute_exactly_not_only_another_green_case()
        {
            using var s = new Setup(Files("src/OrderService.cs").ThenAnswer(Right).ThenAnswer("Done."),
                test: (r, _) => r.Read("src/OrderService.cs") == Service ? "OrderServiceTests.Adds" : null);
            s.Test.AlterReport = (report, filter) =>
            {
                if (filter != "FullyQualifiedName=OrderServiceTests.Adds") return;
                report.Tests!.Cases.Clear();
                report.Tests.Cases.Add(new TestCaseResult("OtherTests.Adds", "Passed", null, null, null) { Source = "tests/OrderTests.dll" });
                report.Tests.Total = report.Tests.Passed = 1;
            };
            await s.Run("OrderServiceTests가 실패해요. 고쳐 주세요.");
            Assert.Contains("FullyQualifiedName=OrderServiceTests.Adds", s.Test.Filters);
            Assert.Null(s.Test.Filters.Last());
            Assert.Contains("do not claim", s.Asked(2));
        }

        [Fact]
        public async Task Tests_that_fail_without_the_change_too_do_not_count_against_it()
        {
            using var s = new Setup(Files("src/OrderService.cs").ThenAnswer(Right).ThenAnswer("Done."), test: (_, _) => "Old.Broken(1)");
            await s.Run();
            Assert.Contains("i = 0;", s.Repo.Read("src/OrderService.cs"));
            Assert.Equal(new[] { "related", "FullyQualifiedName~Old.Broken" }, s.Test.Filters);
            Assert.Contains("failed in the earlier runs with and without it: Old.Broken(1)", s.Asked(2));
            Assert.Contains("Verify it again before claiming success.", s.Asked(2));
            Assert.Equal("read edit", s.Tools.Substring(0, 9));
        }

        [Fact]
        public async Task Of_a_long_file_only_the_chosen_members_are_shown()
        {
            using var s = new Setup(Files("src/OrderService.cs").ThenAnswer("{\"members\":[\"OrderService.Total\"]}").ThenAnswer("MORE: Stock.Count, Nothing").ThenAnswer(Right.Replace("src/OrderService.cs", "OrderService.cs")).ThenAnswer("Done."),
                set: c => c.Llm.ContextWindow = 32768, large: true);
            // Lines without a member around them make the file too long to show whole.
            s.Repo.Write("src/OrderService.cs", Service.Replace("    }\n}\n", "\n" + string.Concat(Enumerable.Range(0, 900).Select(i => $"        public int Other{i}() => {i}; // one of many\n")) + "    }\n}\n"));
            await s.Run();
            Assert.Contains("OrderService.Total: public int Total(int[] lines) (lines 7-12)", s.Asked(1));
            Assert.Contains("FILE: src/OrderService.cs (lines 5-12)", s.Asked(2));
            Assert.DoesNotContain("Other1", s.Asked(2));
            Assert.Contains("FILE: src/Stock.cs (lines 5-5)", s.Asked(3));
            Assert.Contains("i = 0;", s.Repo.Read("src/OrderService.cs"));
        }

        [Fact]
        public async Task For_names_that_are_not_there_it_shows_what_comes_close()
        {
            using var s = new Setup(Files("src/OrderService.cs").ThenAnswer("MORE: StockService, StockCounter").ThenAnswer("MORE: Stock").ThenAnswer(Right).ThenAnswer("Done."));
            for (int i = 0; i < 30; i++) s.Repo.Write($"src/A{i}.cs", $"class Warehouse{i} {{ }}\n");
            await s.Run();
            Assert.DoesNotContain("You asked for", s.Asked(1));
            Assert.Contains("You asked for StockService, StockCounter: there is no such code besides what is shown, or no room for it. Files that come closest, with what they declare:\n- src/Stock.cs: class Stock", s.Asked(2));
            Assert.DoesNotContain("- src/OrderService.cs", s.Asked(2));
            Assert.Contains("answer only with a line \"MORE: \"", s.Asked(2));
            Assert.Contains("FILE: src/Stock.cs", s.Asked(3));
            Assert.DoesNotContain("You asked for", s.Asked(3));
            Assert.Contains("i = 0;", s.Repo.Read("src/OrderService.cs"));
        }

        const string TestFile = "tests/OrderServiceTests.cs";

        const string Tests = "using Xunit;\n\nnamespace Shop.Tests\n{\n    public class OrderServiceTests\n    {\n        static OrderService New() => new OrderService();\n\n" +
                             "        [Fact]\n        public void Adds()\n        {\n            Assert.NotNull(New());\n        }\n    }\n}\n";

        const string Showing = "Here it is:\n```csharp\n[Fact]\npublic void The_first_line_counts()\n{\n    Assert.Equal(3, New().Total(new[] { 1, 2 }));\n}\n```\n";

        /// <summary>A repository with a test class; its new test fails as long as the loop starts at 1.</summary>
        static Setup WithTests(ScriptedLlm llm, Func<TempRepo, string?, string?>? test = null)
        {
            var s = new Setup(llm, test: test ?? ((r, _) => r.Read(TestFile).Contains("The_first_line_counts") && !r.Read("src/OrderService.cs").Contains("i = 0;") ? "Shop.Tests.OrderServiceTests.The_first_line_counts" : null));
            s.Repo.Write(TestFile, Tests);
            return s;
        }

        [Fact]
        public async Task A_test_that_fails_because_of_the_bug_comes_before_the_change()
        {
            using var s = WithTests(Files("src/OrderService.cs").ThenAnswer(Showing).ThenAnswer(Right).ThenAnswer("고쳤습니다."));
            var result = await s.Run();

            Assert.Equal(("고쳤습니다.", 4), (result.FinalText, result.Steps));
            Assert.Contains("The test class, tests/OrderServiceTests.cs:\n```csharp\nusing Xunit;\n", s.Asked(1));
            Assert.Contains("FILE: src/OrderService.cs\n", s.Asked(1));
            Assert.Contains("This test shows the bug. It was added to tests/OrderServiceTests.cs and fails", s.Asked(2));
            Assert.Contains("int i = 0;", s.Repo.Read("src/OrderService.cs"));
            Assert.Equal(Tests.Replace("New());\n        }\n", "New());\n        }\n\n        [Fact]\n        public void The_first_line_counts()\n        {\n            Assert.Equal(3, New().Total(new[] { 1, 2 }));\n        }\n"), s.Repo.Read(TestFile));

            Assert.Equal("read read edit test edit build test test", s.Tools);
            Assert.Equal(new string?[] { "FullyQualifiedName=Shop.Tests.OrderServiceTests.The_first_line_counts", "FullyQualifiedName=Shop.Tests.OrderServiceTests.The_first_line_counts", null }, s.Test.Filters);
            Assert.Contains("The new test Shop.Tests.OrderServiceTests.The_first_line_counts failed before the change and passes now. If the request asks for nothing else", s.Asked(3));
            Assert.Equal((1, 1), (s.Stats[AgentStats.PipelineReproduced], s.Stats[AgentStats.PipelineFinished]));
        }

        [Fact]
        public async Task Named_reproducer_is_not_independent_regression_evidence()
        {
            using var s = WithTests(Files("src/OrderService.cs", TestFile).ThenAnswer(Showing).ThenAnswer(Right).ThenAnswer("Done."));
            s.Test.AlterReport = (report, filter) =>
            {
                if (filter != null || report.Outcome != CheckOutcome.Passed) return;
                report.Tests!.Cases.Clear();
                report.Tests.Cases.Add(new TestCaseResult("Shop.Tests.OrderServiceTests.The_first_line_counts", "Passed", null, null, null) { Source = "tests/OrderTests.dll" });
                report.Tests.Total = report.Tests.Passed = 1;
            };
            await s.Run();
            Assert.Equal(new string?[] { "FullyQualifiedName=Shop.Tests.OrderServiceTests.The_first_line_counts", "FullyQualifiedName=Shop.Tests.OrderServiceTests.The_first_line_counts", null }, s.Test.Filters);
            Assert.Contains("independent regression", s.Asked(3));
            Assert.Contains("do not claim", s.Asked(3));
        }

        [Fact]
        public async Task Named_reproducer_and_full_independent_regression_prove_candidate()
        {
            using var s = WithTests(Files("src/OrderService.cs", TestFile).ThenAnswer(Showing).ThenAnswer(Right).ThenAnswer("Done."));
            s.Test.AlterReport = (report, filter) =>
            {
                if (filter != null || report.Outcome != CheckOutcome.Passed) return;
                report.Tests!.Cases.Clear();
                foreach (var method in new[] { "Shop.Tests.OrderServiceTests.The_first_line_counts", "Shop.Tests.OrderServiceTests.Independent" })
                    report.Tests!.Cases.Add(new TestCaseResult(method, "Passed", null, null, null) { Source = "tests/OrderTests.dll" });
                report.Tests!.Total = report.Tests.Passed = 2;
            };
            await s.Run();
            Assert.Null(s.Test.Filters.Last());
            Assert.Contains("independent regression", s.Asked(3));
            Assert.DoesNotContain("do not claim", s.Asked(3));
        }

        [Fact]
        public async Task A_change_the_test_still_fails_with_is_taken_back()
        {
            using var s = WithTests(Files("src/OrderService.cs", TestFile).ThenAnswer(Showing).ThenAnswer(Block("i = 1;", "i = 2;"))
                .ThenAnswer("CAUSE: the test\nFILE: tests/OrderServiceTests.cs\n<<<<<<< SEARCH\n            Assert.Equal(3, New().Total(new[] { 1, 2 }));\n=======\n>>>>>>> REPLACE\n").ThenAnswer(Right).ThenAnswer("Done."));
            await s.Run();
            Assert.Contains("the test that shows the bug still fails: this was not the cause, or not all of it.", s.Asked(3));
            Assert.Contains("The test that shows the bug stays as it is.", s.Asked(4));
            Assert.Contains("int i = 0;", s.Repo.Read("src/OrderService.cs"));
            Assert.Contains("The_first_line_counts", s.Repo.Read(TestFile));

            // That it fails without the change too is what it is for: no run to find that out.
            Assert.Equal(4, s.Test.Filters.Count);
        }

        [Fact]
        public async Task A_test_that_does_not_show_the_bug_is_written_again_or_left_out()
        {
            // Different expected behavior, not merely a different method name.
            var passing = Showing.Replace("The_first_line_counts", "Something_else").Replace("Assert.Equal(3,", "Assert.Equal(2,");
            using (var s = WithTests(Files("src/OrderService.cs").ThenAnswer(passing).ThenAnswer(Showing).ThenAnswer(Right).ThenAnswer("Done.")))
            {
                await s.Run();
                Assert.Contains("What is wrong with it:\nIt passes although the bug is there", s.Asked(2));
                Assert.DoesNotContain("Something_else", s.Repo.Read(TestFile));
                Assert.Contains("The_first_line_counts", s.Repo.Read(TestFile));
                Assert.Equal("read read edit test edit build test test", s.Tools);
            }

            using (var s = WithTests(Files("src/OrderService.cs").ThenAnswer(passing).ThenAnswer("I would call Total.").ThenAnswer(Right).ThenAnswer("Done.")))
            {
                await s.Run();
                Assert.Equal(Tests, s.Repo.Read(TestFile));
                Assert.Contains("no test shows the bug", s.Asked(4));
                Assert.Equal(0, s.Stats[AgentStats.PipelineReproduced]);
            }

            using (var s = WithTests(Files("src/OrderService.cs").ThenAnswer("NONE. What should come out is not said.").ThenAnswer(Right).ThenAnswer("Done.")))
            {
                await s.Run();
                Assert.Equal("read edit build test", s.Tools);
            }
        }

        [Fact]
        public async Task A_filtered_run_with_other_failures_is_not_isolated_reproduction_evidence()
        {
            using var s = WithTests(Files("src/OrderService.cs").ThenAnswer(Showing).ThenAnswer("NONE")
                .ThenAnswer(Right).ThenAnswer("Done."),
                test: (repo, filter) => filter?.StartsWith("FullyQualifiedName=", StringComparison.Ordinal) == true
                    ? "Shop.Tests.OrderServiceTests.The_first_line_counts Shop.Tests.OrderServiceTests.Unrelated" : null);
            await s.Run();
            Assert.Contains("also failed unrelated tests", s.Asked(2));
            Assert.Equal(0, s.Stats[AgentStats.PipelineReproduced]);
            Assert.Equal(Tests, s.Repo.Read(TestFile));
        }

        [Fact]
        public async Task A_test_that_fails_before_it_does_what_the_request_says_is_written_again()
        {
            var early = Showing.Replace("    Assert.Equal(3, New().Total(new[] { 1, 2 }));", "    var service = New();\n    Assert.Equal(7, service.Total(new[] { 7 })); // fails here\n    int total = service.Total(new[] { 1, 2 });\n    Assert.Equal(3, total);");
            using var s = WithTests(Files("src/OrderService.cs").ThenAnswer(early).ThenAnswer(Showing).ThenAnswer(Right).ThenAnswer("Done."));
            await s.Run();
            Assert.Contains("What is wrong with it:\nIt fails at `Assert.Equal(7, service.Total(new[] { 7 }));` and never gets to `int total = service.Total(new[] { 1, 2 });`, so what it sets up", s.Asked(2));
            Assert.DoesNotContain("fails here", s.Repo.Read(TestFile));
            Assert.Contains("int i = 0;", s.Repo.Read("src/OrderService.cs"));
            Assert.Equal((1, 1), (s.Stats[AgentStats.PipelineReproduced], s.Stats[AgentStats.PipelineFinished]));
        }

        [Theory]
        [InlineData("Assert.Equal(1, s.Count);|s.Add(2);|Assert.Equal(3, s.Count);", "s.Add(2);")]
        [InlineData("Assert.Equal(1, s.Count);|var two = s.Add(2);", "var two = s.Add(2);")]
        [InlineData("Assert.Equal(1, s.Count);|s.Count = 2;", "s.Count = 2;")]
        [InlineData("Assert.Equal(1, s.Count);|Assert.Throws<Exception>(() => s.Take(5));", "Assert.Throws<Exception>(() => s.Take(5));")]
        [InlineData("s.Count.Should().Be(1);|await s.AddAsync(2);", "await s.AddAsync(2);")]
        [InlineData("Assert.Equal(1, s.Count);|Assert.Equal(3, s.Total());", null)] // only checks what came out
        [InlineData("Assert.Equal(1, s.Count);|int expected = 3;|Assert.Equal(expected, s.Total);", null)]
        [InlineData("Assert.Throws<Exception>(() => s.Take(5));|s.Add(2);", null)] // it is a step itself
        [InlineData("var error = Assert.Throws<Exception>(() => s.Take(5));|Assert.Equal(1, s.Count);", null)]
        [InlineData("s.Take(5);|s.Add(2);", null)] // the code stopped, not an assertion
        public void The_step_a_test_did_not_get_to(string statements, string? next)
        {
            using var repo = new TempRepo();
            repo.Write(TestFile, Tests.Replace("            Assert.NotNull(New());\n", "            var s = New();\n            " + statements.Replace("|", "\n            ") + "\n"));
            var map = new CodeMap(repo.Context(), new SymbolIndex());
            var target = new TestClass(TestFile, "Shop.Tests.OrderServiceTests", new[] { "Adds" });
            var test = new NewTest("Shop.Tests.OrderServiceTests.Adds", "", "", "", 0, 0);
            int line = repo.Read(TestFile).Split('\n').ToList().FindIndex(l => l.Contains("var s = New();")) + 2;

            Assert.Equal(next is null ? null : "`" + next + "`", map.NotReached(target, test, line)?.Next);
            Assert.Null(map.NotReached(target, test, line - 1));
            Assert.Null(map.NotReached(target, test, 1));
        }

        [Theory]
        [InlineData("OrderService의 합계가 잘못 나와요. 테스트는 추가하지 말고 고쳐 주세요.")]
        [InlineData("OrderService.Total returns the wrong sum. Fix the bug without adding tests.")]
        public async Task No_test_is_written_when_the_request_wants_none(string request)
        {
            using var s = WithTests(Files("src/OrderService.cs").ThenAnswer(Right).ThenAnswer("Done."));
            await s.Run(request);
            Assert.Equal(Tests, s.Repo.Read(TestFile));
            Assert.Contains("int i = 0;", s.Repo.Read("src/OrderService.cs"));
        }

        [Fact]
        public async Task The_test_stays_when_the_bug_is_not_fixed()
        {
            using var s = WithTests(Files("src/OrderService.cs").ThenAnswer(Showing).ThenAnswer(Block("i = 1;", "i = 2;")).ThenAnswer(Block("i = 1;", "i = 3;")).ThenAnswer(Block("i = 1;", "i = 4;")).ThenAnswer("Not fixed."));
            await s.Run();
            Assert.Contains("int i = 1;", s.Repo.Read("src/OrderService.cs"));
            Assert.Contains("The_first_line_counts", s.Repo.Read(TestFile));
            Assert.Contains("Only the test Shop.Tests.OrderServiceTests.The_first_line_counts was added: it shows the bug", s.Asked(5));
            Assert.Equal("read read edit test", s.Tools);
            Assert.Equal(0, s.Stats[AgentStats.PipelineFinished]);
        }

        [Fact]
        public void A_test_is_taken_from_a_whole_class_and_long_test_classes_are_shown_in_part()
        {
            using var repo = new TempRepo();
            var many = string.Concat(Enumerable.Range(1, 60).Select(i => "\n        [Fact]\n        public void Case_#()\n        {\n            Assert.Equal(#, New().Total(new[] { # }));\n        }\n".Replace("#", i.ToString())));
            repo.Write(TestFile, Tests.Replace("New());\n        }\n", "New());\n        }\n" + many));
            var map = new CodeMap(repo.Context(), new SymbolIndex());
            var target = Assert.Single(map.TestClasses(map.Files("orders", Array.Empty<string>(), CancellationToken.None)));
            Assert.Equal(("Shop.Tests.OrderServiceTests", 61), (target.Name, target.Tests.Count));

            var part = map.Excerpt(target, 400);
            Assert.StartsWith("using Xunit;\n", part);
            Assert.Contains("static OrderService New()", part);
            Assert.Contains("public void Adds()", part);
            Assert.Contains("        // ...\n    }\n", part);
            Assert.DoesNotContain("Case_60", part);

            // Only the new one, at the end, with the indentation of the class.
            var answer = "```csharp\nusing Xunit;\npublic class OrderServiceTests\n{\n  [Fact]\n  public void Adds() { }\n\n  [Fact]\n  public void New_one()\n  {\n    var text = @\"a\n  b\";\n  }\n}\n```";
            var (test, _) = map.ReadTest(target, answer);
            Assert.Equal("Shop.Tests.OrderServiceTests.New_one", test!.Name);
            Assert.Equal("        [Fact]\n        public void New_one()\n        {\n          var text = @\"a\n  b\";\n        }", test.Code);
            Assert.Contains("public void Case_60()", test.Old + repo.Read(TestFile).Split('\n')[test.Line]);
            Assert.StartsWith(test.Old + "\n\n        [Fact]", test.New);

            Assert.Contains("has Adds already", map.ReadTest(target, "```csharp\n[Fact]\npublic void Adds() { }\n```").Problem);
            Assert.Contains("not valid C#", map.ReadTest(target, "```csharp\n[Fact]\npublic void Broken() { var x = ; }\n```").Problem);
            Assert.Contains("no test method", map.ReadTest(target, "Call Total.").Problem);
        }

        [Fact]
        public async Task The_members_of_the_types_the_code_uses_are_shown()
        {
            using var s = new Setup(Files("src/OrderService.cs").ThenAnswer(Right.Replace("i = 0;", "i = _stock.First();")).ThenAnswer(Right).ThenAnswer("Done."),
                build: (r, _) => r.Read("src/OrderService.cs").Contains("First()") ? "error" : null);
            s.Repo.Write("src/Stock.cs", "namespace Shop\n{\n    public class Stock : Store<int>\n    {\n        int _hidden;\n        public int Count;\n        public int Of(string id) => 0;\n    }\n}\n");
            s.Repo.Write("src/Store.cs", "namespace Shop\n{\n    public class Store<T>\n    {\n        public T Get(string id) => default;\n    }\n}\n");
            await s.Run();
            Assert.Contains("(signatures only; use no member of them that is not listed):\npublic class Stock : Store<int> { int Count; int Of(string id); }\npublic class Store<T> { T Get(string id); }\n", s.Asked(1));

            // Not of what is shown anyway.
            Assert.DoesNotContain("class OrderService {", s.Asked(1));
        }

        [Fact]
        public async Task A_file_asked_for_in_words_is_shown_and_a_block_without_a_file_goes_where_its_lines_are()
        {
            var noFile = Right.Replace("FILE: src/OrderService.cs\n", "");
            using var s = new Setup(Files("src/Stock.cs").ThenAnswer("I need the code of `src/OrderService.cs`. Please provide it.").ThenAnswer(noFile).ThenAnswer("Done."));
            await s.Run();
            Assert.DoesNotContain("FILE: src/OrderService.cs", s.Asked(1));
            Assert.Contains("FILE: src/OrderService.cs\n", s.Asked(2));
            Assert.Contains("i = 0;", s.Repo.Read("src/OrderService.cs"));
            Assert.Equal("read read edit build test", s.Tools);
        }

        [Fact]
        public async Task It_says_why_when_the_model_does_not_answer()
        {
            var llm = Files("src/OrderService.cs").Then(new ChatResponse { Content = "", FinishReason = "length" }).Then(new ChatResponse { Content = "", FinishReason = "length" }).ThenAnswer("Which total?");
            using var s = new Setup(llm);
            var notices = new Notices();
            var result = await s.Agent.RunAsync(Request, notices, CancellationToken.None);
            Assert.Equal("Which total?", result.FinalText);
            Assert.Equal(new[] { false, false, true, false }, llm.Requests.Select(r => r.ThinkLess));
            Assert.Contains("The model did not answer: the answer was empty (finish_reason length).", notices.All);
        }

        [Fact]
        public async Task In_a_large_repository_the_model_first_says_which_words_to_look_for()
        {
            var llm = new ScriptedLlm().ThenAnswer("{\"words\":[\"total\",\"lines\"]}").ThenAnswer("{\"files\":[\"src/OrderService.cs\"]}").ThenAnswer(Right).ThenAnswer("Done.");
            using var s = new Setup(llm, set: c => c.Llm.ContextWindow = 4096);
            for (int i = 0; i < 120; i++) s.Repo.Write($"src/A{i}.cs", $"class Warehouse{i} {{ public int Capacity{i}; public void Describe{i}() {{ }} public void Release{i}() {{ }} }}\n");
            await s.Run("합계가 잘못 나와요. 고쳐 주세요.");
            Assert.Contains("Which words are likely", s.Asked(0));
            Assert.Contains("more are not listed):\n- src/OrderService.cs", s.Asked(1));
            Assert.Contains("i = 0;", s.Repo.Read("src/OrderService.cs"));
        }

        [Theory]
        [InlineData("Total은 무슨 일을 해?")]
        [InlineData("OrderService에 Cancel을 추가해 줘")]
        public async Task Other_requests_go_the_ordinary_way(string request)
        {
            using var s = new Setup(new ScriptedLlm().ThenAnswer("Answer."));
            await s.Run(request);
            Assert.Equal(0, s.Stats[AgentStats.PipelineStarted]);
            Assert.NotEmpty(s.Llm.Requests[0].Tools);
        }

        [Fact]
        public async Task Without_checks_it_says_so()
        {
            using var s = new Setup(Files("src/OrderService.cs").ThenAnswer(Right).ThenAnswer("Done."), set: c => c.Build.Verify = "off");
            await s.Run();
            Assert.Empty(s.Build.Filters);
            Assert.Contains("It was not built or tested", s.Asked(2));
        }

        [Fact]
        public async Task With_tools_in_the_text_the_calls_can_be_read()
        {
            using var s = new Setup(Files("src/OrderService.cs").ThenAnswer(Right).ThenAnswer("Done."), set: c => c.Llm.ToolMode = "text");
            await s.Run();
            Assert.Contains("<tool_call>\n{\"name\":\"read\",\"arguments\":{\"path\":\"src/OrderService.cs\"}}\n</tool_call>", s.History[1].RawContent);
        }

        [Fact]
        public void Blocks_are_read_as_small_models_write_them()
        {
            var shown = new[] { "src/A.cs", "src/B.cs" };
            var answer = EditBlocks.Parse("**CAUSE:** the loop\nstarts late\n\n### FILE: `A.cs`\n```csharp\n<<<<<<< SEARCH\n  a\n=======\n  b\n  c\n>>>>>>> REPLACE\n```\n\nsrc/B.cs\n<<<<<<<\n```\nx\n```\n=======\n>>>>>>> REPLACE\n", shown);
            Assert.Equal("the loop starts late", answer.Cause);
            Assert.Equal(new[] { new EditBlocks.Edit("src/A.cs", "  a", "  b\n  c"), new EditBlocks.Edit("src/B.cs", "x", "") }, answer.Edits);

            Assert.Null(EditBlocks.Parse("<<<<<<< SEARCH\na\n=======\nb\n>>>>>>> REPLACE", shown).Edits.Single().Path);
            Assert.Null(EditBlocks.Parse("FILE: src/C.cs\n<<<<<<< SEARCH\na\n=======\nb\n>>>>>>> REPLACE", shown).Edits.Single().Path);
            Assert.Equal(new[] { "Order.Total", "Stock" }, EditBlocks.Parse("MORE: `Order.Total`, Stock", shown).More);
            Assert.Empty(EditBlocks.Parse("<<<<<<< SEARCH\na\n=======\nb", shown).Edits);
        }

        [Fact]
        public void A_message_quoted_in_the_request_points_at_the_code_that_has_it()
        {
            using var repo = new TempRepo();
            for (int i = 0; i < 6; i++) repo.Write($"src/A{i}.cs", $"class A{i} {{ string s = \"{(i == 4 ? "재고가 부족합니다." : "ok")}\"; }}\n");
            var context = repo.Context(rules: new[] { new Core.Permissions.PermissionRule("read", "src/A0.cs", Core.Permissions.PermissionEffect.Deny) });
            var files = new CodeMap(context, new SymbolIndex()).Files("\"재고가 부족합니다\"가 잘못 나와요", Array.Empty<string>(), CancellationToken.None);
            Assert.Equal(("src/A4.cs", true, 5), (files[0].Path, files[0].Named, files.Count));
        }

        [Fact]
        public void The_setting_turns_it_on()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            using (var off = AppHost.Create(repo.Root, config, null)) Assert.Null(off.Agent.Pipeline);
            config.Agent.Pipeline = "bugfix";
            using (var on = AppHost.Create(repo.Root, config, null)) Assert.NotNull(on.Agent.Pipeline);
            config.Agent.Pipeline = "yes";
            using (var wrong = AppHost.Create(repo.Root, config, null)) Assert.Contains(wrong.Notices, n => n.Contains("agent.pipeline: 'yes'"));
        }
    }
}
