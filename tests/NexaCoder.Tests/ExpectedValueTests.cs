using System;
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
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>agent.testVotes: whether a new test that fails is wrong, or the code it calls.</summary>
    public class ExpectedValueTests
    {
        const string TestFile = "tests/ShelfTests.cs";
        const string CodeFile = "src/Shelf.cs";
        const string Before = "class Shelf\n{\n    public int Count;\n}\n";
        const string OldTests = "class ShelfTests\n{\n    [Fact]\n    public void Old_test()\n    {\n    }\n}\n";

        static string NewTests(string assertion) =>
            "class ShelfTests\n{\n    static Shelf Filled(int count) => new Shelf { Count = count }; // a full one\n\n    [Fact]\n    public void Old_test()\n    {\n    }\n\n" +
            "    /// <summary>10 - 3 = 8.</summary>\n    [Fact]\n    public void New_test()\n    {\n        var shelf = Filled(10);\n        // 10 less 3 is 8\n        shelf.Take(3);\n        Assert.True(shelf.Count == 8);\n        " + assertion + " // so 8\n    }\n}\n";

        const int Line = 18; // of the assertion

        [Theory]
        [InlineData("Assert.Equal(8, shelf.Count);", "Assert.Equal(???, shelf.Count);")]
        [InlineData("Assert.Equal(-8, shelf.Count);", "Assert.Equal(???, shelf.Count);")]
        [InlineData("Assert.AreEqual(State.Full, shelf.State, \"8\");", "Assert.Equal(???, shelf.State);")]
        [InlineData("Assert.True(shelf.Count > 7);", "Assert.Equal(???, shelf.Count > 7);")]
        [InlineData("Assert.Equal(other.Count, shelf.Count);", null)] // worked out by code
        [InlineData("Assert.Equal(Filled(8).Count, shelf.Count);", null)]
        [InlineData("Assert.Throws<Exception>(() => shelf.Take(8));", null)]
        [InlineData("shelf.Take(1);", null)]
        public void The_expected_value_is_taken_out_with_every_comment_about_it(string assertion, string? shown)
        {
            var hidden = TestValue.Hide(NewTests(assertion), Line, new[] { Before });
            Assert.Equal(shown is not null, hidden is not null);
            if (hidden is null) return;
            Assert.Equal($"    public void Test()\n    {{\n        var shelf = Filled(10);\n        shelf.Take(3);\n        {shown}\n    }}\n", hidden.Test);
            Assert.Equal("    static Shelf Filled(int count) => new Shelf { Count = count };\n", hidden.Helpers.TrimEnd('\n') + "\n");
            Assert.Equal(Before.TrimEnd('\n'), hidden.Code.TrimEnd('\n'));
        }

        [Theory]
        [InlineData("Assert.Equal(80000m, order.Total(80000m));", "90000", "Assert.Equal(90000m, order.Total(80000m))")]
        [InlineData("Assert.Equal(80000m, order.Total);", "`90000m`", "Assert.Equal(90000m, order.Total)")]
        [InlineData("Assert.Equal(1, shelf.Count);", "10;", "Assert.Equal(10, shelf.Count)")]
        [InlineData("Assert.Equal(OrderStatus.Open, order.Status);", "Paid", "Assert.Equal(OrderStatus.Paid, order.Status)")]
        [InlineData("Assert.Equal(OrderStatus.Open, order.Status);", "OrderStatus.Paid", "Assert.Equal(OrderStatus.Paid, order.Status)")]
        [InlineData("Assert.Equal(\"a.b\", name);", "\"c\"", "Assert.Equal(\"c\", name)")]
        [InlineData("Assert.Equal(1.5, rate);", "null", "Assert.Equal(null, rate)")]
        [InlineData("Assert.True(shelf.IsTrue(1));", "false", "Assert.False(shelf.IsTrue(1))")]
        [InlineData("Assert.IsFalse(shelf.Full, \"no\");", "true", "Assert.IsTrue(shelf.Full, \"no\")")]
        public void The_right_value_is_written_as_the_wrong_one_was(string assertion, string value, string corrected) =>
            Assert.Equal(corrected, TestValue.Hide(NewTests(assertion), Line, Array.Empty<string>())!.With(value));

        [Theory]
        [InlineData("Assert.Equal() Failure\r\nExpected: 1\r\nActual:   10", "1", "10")]
        [InlineData("Assert.Equal() Failure: Values differ\nExpected: Paid\nActual:   Open", "Paid", "Open")]
        [InlineData("Assert.AreEqual failed. Expected:<8>. Actual:<7>. ", "8", "7")]
        [InlineData("  Expected: 8.50m\n  But was:  7\n", "8.50m", "7")]
        [InlineData("System.InvalidOperationException : no", null, null)]
        public void Both_values_are_read_from_the_message(string message, string? expected, string? actual)
        {
            var parts = ExpectedValue.Parts(message);
            Assert.Equal((expected, actual), (parts?.Expected, parts?.Actual));
        }

        [Theory]
        [InlineData("90000m", "90000.0")]
        [InlineData("100_000", "100000")]
        [InlineData("OrderStatus.Paid", "Paid")]
        [InlineData("`True`;", "true")]
        [InlineData("null", "(null)")]
        [InlineData("-3", "-3.00")]
        [InlineData("stock: 10", "10")]
        [InlineData("10 - 3 = `7`", "7")]
        [InlineData("a literal: OrderStatus.Paid", "Paid")]
        public void The_same_value_can_be_written_in_two_ways(string one, string other) => Assert.Equal(ExpectedValue.Normal(one), ExpectedValue.Normal(other));

        [Theory]
        [InlineData("8", "7")]
        [InlineData("\"1.0\"", "1")] // a text is not a number
        [InlineData("\"a: b\"", "b\"")]
        [InlineData("10 - 3", "3")]
        [InlineData("Paid", "Open")]
        public void Different_values_stay_different(string one, string other) => Assert.NotEqual(ExpectedValue.Normal(one), ExpectedValue.Normal(other));

        /// <summary>test: the new test fails as long as the file has the wrong value.</summary>
        sealed class TestRun : ITool
        {
            readonly TempRepo _repo;
            readonly string _stack;

            public TestRun(TempRepo repo, string stack)
            {
                _repo = repo;
                _stack = stack;
            }

            public string Name => "test";
            public string Description => "fake";
            public JsonObject Parameters { get; } = Schema.Object();
            public bool IsReadOnly => true;
            public string Summarize(ToolArgs args) => Name;

            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
            {
                bool fails = _repo.Read(TestFile).Contains("Assert.Equal(8,");
                var report = new CheckReport(fails ? CheckOutcome.Failed : CheckOutcome.Passed, fails ? "Tests FAILED" : "Tests passed") { Tests = new TestRunSummary { Failed = fails ? 1 : 0 } };
                if (fails) report.Tests.Failures.Add(new TestCaseResult("Shop.ShelfTests.New_test", "Failed", "Assert.Equal() Failure\r\nExpected: 8\r\nActual:   7", _stack.Replace("{tests}", _repo.Path_(TestFile)).Replace("{code}", _repo.Path_(CodeFile)), null));
                context.Verification.Record(new CheckJob { IsTest = true, IsDefaultTarget = true, Display = "fake" }, report, context.Backups.Version);
                return Task.FromResult(new ToolResult(report.Text, fails));
            }
        }

        static string Says(string value) => new JsonObject { ["steps"] = "10 on the shelf, 3 taken.", ["value"] = value }.ToJsonString();

        /// <summary>The model writes the code and the test, runs it twice and ends; <paramref name="votes"/> are its answers to the question in between.</summary>
        static Task<(ScriptedLlm Llm, CodingAgent Agent, string Result)> RunAsync(TempRepo repo, int testVotes, string stack, params string[] votes) =>
            RunAsync("Add a method Take to Shelf that takes some away, with a test.", repo, testVotes, stack, votes);

        static async Task<(ScriptedLlm Llm, CodingAgent Agent, string Result)> RunAsync(string request, TempRepo repo, int testVotes, string stack, params string[] votes)
        {
            repo.Write(CodeFile, Before);
            repo.Write(TestFile, OldTests);
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Agent.SelfReview = false;
            config.Agent.ConnectedCode = "off";
            config.Agent.TestVotes = testVotes;
            config.Agent.EditVotes = 0;
            var llm = new ScriptedLlm().ThenCall("read", new { path = CodeFile }).ThenCall("read", new { path = TestFile })
                .ThenCall("edit", new { path = CodeFile, old_string = "    public int Count;\n", new_string = "    public int Count;\n    public void Take(int count) => Count -= count;\n" })
                .ThenCall("write", new { path = TestFile, content = NewTests("Assert.Equal(8, shelf.Count);") }).ThenCall("test", new { });
            foreach (var vote in votes) llm.ThenAnswer(Says(vote));
            llm.ThenCall("test", new { }).ThenAnswer("Take is there, but its test fails.").ThenAnswer("Its test fails.").ThenAnswer("Its test fails.").ThenAnswer("Its test fails.").ThenAnswer("Its test fails.");
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new WriteTool()).Add(new TestRun(repo, stack)), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""))
            {
                HideValue = (path, line, before) => TestValue.Hide(System.IO.File.ReadAllText(path), line, before),
            };
            await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);
            return (llm, agent, agent.Session.History.Where(m => m.Role == Roles.Tool).Select(m => m.Content!).First(c => c.Contains("Tests FAILED")));
        }

        const string InTest = "   at ShelfTests.New_test() in {tests}:line 18\r\n";

        [Fact]
        public async Task When_most_answers_are_what_the_code_gives_the_test_is_wrong()
        {
            using var repo = new TempRepo();
            var (llm, agent, result) = await RunAsync(repo, 3, InTest, "7", "8", "7");

            Assert.Contains("[next] The test New_test is wrong, not the code", result);
            Assert.Contains("line 18 of tests/ShelfTests.cs is 7, and that is what the code gives. The 8 there was a mistake.", result);
            Assert.Contains("`Assert.Equal(8, shelf.Count)` becomes `Assert.Equal(7, shelf.Count)`", result);
            Assert.DoesNotContain("so it can be wrong itself", result);
            Assert.Equal(1, agent.Context.Stats[AgentStats.TestValueWrong]);

            // The question has the request, the code from before and the test, but neither of the two values.
            var question = llm.Requests[5].Messages.Last().Content!;
            Assert.Contains("Add a method Take to Shelf", question);
            Assert.Contains("class Shelf\n{\n    public int Count;\n}", question);
            Assert.Contains("Assert.Equal(???, shelf.Count);", question);
            Assert.DoesNotContain("Count -= count", question);
            Assert.DoesNotContain("8", question);

            // Every other hint about the failure says the same: in a summary, for reads and for edits that change nothing.
            var context = agent.Context;
            Assert.StartsWith("[next] The test New_test is wrong", new NextStep(context).Failure());
            Assert.StartsWith("line 18 of tests/ShelfTests.cs, `Assert.Equal(8, shelf.Count);", new NextStep(context).LineToCorrect());
            Assert.StartsWith("You want this code to stay as it is, and it can. The test New_test is wrong", NextStep.NewTestInstead(context, repo.Path_(CodeFile)));

            // The second run failed in the same way: the answer is there already.
            Assert.Equal(2, agent.Session.History.Count(m => m.Role == Roles.Tool && m.Content!.Contains("The test New_test is wrong, not the code")));
            Assert.Equal(3, llm.Requests.Count(r => r.Messages.Last().Content!.Contains("What value belongs at ???")));
        }

        [Fact]
        public async Task The_next_run_starts_anew()
        {
            using var repo = new TempRepo();
            var (_, agent, _) = await RunAsync(repo, 3, InTest, "7", "7"); // certain after two
            Assert.NotNull(agent.Context.Verification.Verdict);
            agent.Context.Verification.Record(new CheckJob { IsTest = true }, new CheckReport(CheckOutcome.Passed, "Tests passed"), agent.Context.Backups.Version);
            Assert.Null(agent.Context.Verification.Verdict);
        }

        [Theory]
        [InlineData(3, InTest, "7", "8", "9")] // no two agree
        [InlineData(3, InTest, "8", "8")] // what the test expects: the same mistake can be made twice
        [InlineData(3, InTest, "9", "9")] // neither of the two
        [InlineData(0, InTest)] // not asked
        [InlineData(3, "   at Shelf.Take() in {code}:line 4\r\n   at ShelfTests.New_test() in {tests}:line 18\r\n")] // the code threw
        public async Task Otherwise_the_model_is_told_what_it_was_told_before(int testVotes, string stack, params string[] votes)
        {
            using var repo = new TempRepo();
            var (_, agent, result) = await RunAsync(repo, testVotes, stack, votes);
            Assert.Contains("[next] ", result);
            Assert.DoesNotContain("is wrong, not the code", result);
            Assert.Null(agent.Context.Verification.Verdict);
            Assert.Equal(0, agent.Context.Stats[AgentStats.TestValueWrong]);
            Assert.Equal(votes.FirstOrDefault() == "8" ? 1 : 0, agent.Context.Stats[AgentStats.TestValueKept]);
            Assert.Equal(votes.FirstOrDefault() == "9" ? 1 : 0, agent.Context.Stats[AgentStats.TestValueOther]);
        }

        [Fact]
        public async Task A_bug_is_not_asked_about()
        {
            using var repo = new TempRepo();
            var (llm, _, result) = await RunAsync("Fix the bug in Shelf: Count stays the same when some are taken away. Add a test.", repo, 3, InTest);
            Assert.DoesNotContain("is wrong, not the code", result);
            Assert.DoesNotContain(llm.Requests, r => r.Messages.Last().Content!.Contains("What value belongs at ???"));
        }
    }
}
