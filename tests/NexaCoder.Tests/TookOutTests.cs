using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.Editing;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>What a failing test that is older than the request says about the lines the request took out.</summary>
    public class TookOutTests
    {
        const string Stock = "using System;\nusing System.Collections.Generic;\n\n/// <summary>Names ignore case.</summary>\npublic class Stock\n{\n" +
            "    readonly Dictionary<string, int> _all = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);\n\n" +
            "    // How many there are.\n    public int Of(string name) => _all.TryGetValue(name, out var n) ? n : 0;\n}\n";
        const string Tests = "public class StockTests\n{\n    public void Ignores_case() => new Stock().Of(\"PEN\");\n}\n";

        static CheckReport Failed(TempRepo repo, string file = "tests/StockTests.cs") => new(CheckOutcome.Failed, "Tests FAILED")
        {
            Tests = new TestRunSummary { Failures = { new TestCaseResult("T.StockTests.Ignores_case", "Failed", "Expected: 5", $"   at Stock.Of(String name) in {repo.Path_("src/Other.cs")}:line 3\n   at T.StockTests.Ignores_case() in {repo.Path_(file)}:line 3", null) } },
        };

        static async Task<(TempRepo Repo, ToolContext Context)> After(params (string Path, string Old, string New)[] edits)
        {
            var repo = new TempRepo();
            repo.Write("src/Stock.cs", Stock);
            repo.Write("src/Other.cs", "public class Other\n{\n    public int A => 1;\n}\n");
            repo.Write("tests/StockTests.cs", Tests);
            var context = repo.Context();
            foreach (var (path, old, updated) in edits)
            {
                await new ReadTool().Run(context, new { path });
                var result = await new EditTool().Run(context, new { path, old_string = old, new_string = updated });
                Assert.False(result.IsError, result.Output);
            }

            return (repo, context);
        }

        static readonly (string, string, string) Shorter = ("src/Stock.cs", "    readonly Dictionary<string, int> _all = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);\n\n    // How many there are.\n",
            "    readonly Dictionary<string, int> _all = new();\n\n");

        [Fact]
        public async Task The_line_that_is_gone_is_named()
        {
            var (repo, context) = await After(Shorter);
            using (repo)
            {
                Assert.Equal("\n[note] This request did not change tests/StockTests.cs. So unless StockTests.Ignores_case failed before, it fails because of what you changed. " +
                    "Lines of src/Stock.cs that are gone since then:\n    readonly Dictionary<string, int> _all = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);\n" +
                    "Find the line whose effect the test needs, compare it with the one you wrote in its place, and put that effect back.", TookOut.Describe(context, Failed(repo)));
                Assert.Equal(1, context.Stats[AgentStats.TestTookOut]);
            }
        }

        [Fact]
        public async Task Of_two_changed_files_the_one_the_test_uses_is_named()
        {
            var (repo, context) = await After(Shorter, ("src/Other.cs", "    public int A => 1;", "    public int A => 2;"));
            using (repo)
            {
                // Other.cs is in the stack trace of the failure, so it is used as well.
                var note = TookOut.Describe(context, Failed(repo))!;
                Assert.Contains("Lines of src/Stock.cs that are gone", note);
                Assert.Contains("Lines of src/Other.cs that are gone since then:\n    public int A => 1;\n", note);

                var other = new CheckReport(CheckOutcome.Failed, "")
                {
                    Tests = new TestRunSummary { Failures = { new TestCaseResult("StockTests.Ignores_case", "Failed", "", $"   at StockTests.Ignores_case() in {repo.Path_("tests/StockTests.cs")}:line 3", null) } },
                };
                Assert.DoesNotContain("Other.cs", TookOut.Describe(context, other));
            }
        }

        [Fact]
        public async Task Nothing_is_said_when_the_request_changed_the_test_or_took_nothing_out()
        {
            var (repo, context) = await After(Shorter, ("tests/StockTests.cs", "PEN", "Pen"));
            using (repo) Assert.Null(TookOut.Describe(context, Failed(repo)));

            (repo, context) = await After(("src/Stock.cs", "    // How many there are.\n", "    public int Count => _all.Count;\n\n"));
            using (repo)
            {
                Assert.Null(TookOut.Describe(context, Failed(repo)));
                Assert.Null(TookOut.Describe(context, new CheckReport(CheckOutcome.Passed, "")));
            }
        }

        [Fact]
        public void Only_lines_with_code_count_and_their_indentation_does_not() =>
            Assert.Equal(new[] { "b();" }, TookOut.Gone("using A;\n{\n    a();\n    // text\n    b();\n    b();\n}\n", "if (x)\n{\n        a();\n}\n"));
    }
}
