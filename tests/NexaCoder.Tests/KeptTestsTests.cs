using System.Linq;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Build;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A new test written over one that was there, for a request that asks to add tests.</summary>
    public class KeptTestsTests
    {
        const string Path = "Shop.Tests/OrderTests.cs";
        const string Asked = "합계가 100,000원 이상이면 10% 할인해 주세요. 테스트도 추가해 주세요.";

        static readonly string Adds = Test("Total_adds_the_lines", 1000, 1000);
        static readonly string Discount = Test("Total_has_a_discount", 100000, 90000);
        static readonly string Below = Test("Total_below_the_limit_stays", 99999, 99999);

        static readonly SemanticEditCheck Check = new(new SemanticWorkspace()); // one for all: reading the assemblies takes most of the time

        static string Test(string name, int price, int total) =>
            $"        [Fact]\n        public void {name}()\n        {{\n            var order = new Order();\n            order.Add(\"Pen\", {price}m);\n\n            Assert.Equal({total}m, order.Total());\n        }}";

        static string File(params string[] tests) => "namespace Shop.Tests\n{\n    public class OrderTests\n    {\n" + string.Join("\n\n", tests) + "\n    }\n}\n";

        static async Task<ToolContext> OpenAsync(TempRepo repo, string request, params string[] tests)
        {
            repo.Write(Path, File(tests));
            var context = repo.Context();
            context.Request = request;
            context.Backups.CurrentTurn = 1;
            await new ReadTool().Run(context, new { path = Path });
            return context;
        }

        static Task<ToolResult> Edit(ToolContext context, string old, string code) => new EditTool().Run(context, new { path = Path, old_string = old, new_string = code });

        [Fact]
        public async Task The_old_test_stays_and_the_new_one_goes_after_it()
        {
            using var repo = new TempRepo();
            var context = await OpenAsync(repo, Asked, Adds, Test("Total_of_nothing", 0, 0));
            var result = await Edit(context, Adds, Discount);
            Assert.False(result.IsError, result.Output);
            Assert.EndsWith("\n[note] This edit would have written Total_has_a_discount over the test Total_adds_the_lines, and the request asks to add tests. So Total_adds_the_lines stays as it was, " +
                            "and Total_has_a_discount stands after it. If Total_adds_the_lines is wrong, change it with another edit.", result.Output);

            // The next one over the one that this request has added.
            Assert.False((await Edit(context, Discount, Below)).IsError);
            Assert.Equal(File(Adds, Discount, Below, Test("Total_of_nothing", 0, 0)), repo.Read(Path));
            Assert.Equal(2, context.Stats[AgentStats.EditTestKept]);
        }

        [Theory]
        [InlineData("합계가 100,000원 이상이면 10% 할인해 주세요.", "")] // asks for no tests: an old one may not be right any more
        [InlineData("테스트를 새 것으로 교체하고 할인 테스트도 추가해 주세요.", "")]
        [InlineData(Asked, "rename")]
        [InlineData(Asked, "fails")]
        [InlineData(Asked, "value")]
        [InlineData(Asked, "both")]
        public async Task Otherwise_the_edit_is_made_as_it_was_sent(string request, string how)
        {
            using var repo = new TempRepo();
            var context = await OpenAsync(repo, request, Adds);
            if (how == "fails")
            {
                var run = new TestRunSummary { Failed = 1 };
                run.Failures.Add(new TestCaseResult("Shop.Tests.OrderTests.Total_adds_the_lines", "Failed", "Assert.Equal() Failure", "", null));
                context.Verification.Record(new CheckJob { IsDefaultTarget = true, IsTest = true }, new CheckReport(CheckOutcome.Failed, "Tests FAILED") { Tests = run }, context.Backups.Version);
            }

            var code = how switch { "rename" => Adds.Replace("Total_adds_the_lines", "Total_is_the_sum"), "value" => Adds.Replace("1000m", "2000m"), "both" => Adds + "\n\n" + Discount, _ => Discount };
            var result = await Edit(context, Adds, code);
            Assert.False(result.IsError, result.Output);
            Assert.DoesNotContain("[note]", result.Output);
            Assert.Equal(File(code), repo.Read(Path));
            Assert.Equal(0, context.Stats[AgentStats.EditTestKept]);
        }

        [Fact]
        public async Task Replace_symbol_asks_once_before_it_writes_a_test_over_another_one()
        {
            using var repo = new TempRepo();
            repo.Write("Shop.Tests/Shop.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            var context = await OpenAsync(repo, Asked, Adds);
            var call = new { path = Path, symbol = "OrderTests.Total_adds_the_lines", new_code = Discount };
            var result = await new ReplaceSymbolTool(Check).Run(context, call);
            Assert.True(result.IsError, result.Output);
            Assert.Contains("This would write Total_has_a_discount over method Total_adds_the_lines", result.Output);
            Assert.False((await new ReplaceSymbolTool(Check).Run(context, call)).IsError);
        }

        [Theory]
        [InlineData(Asked, "", true)]
        [InlineData("합계가 100,000원 이상이면 10% 할인해 주세요.", "", false)]
        [InlineData(Asked, "rename", false)]
        [InlineData(Asked, "both", false)]
        public void The_review_names_a_test_that_another_one_was_written_over(string request, string how, bool said)
        {
            using var repo = new TempRepo();
            repo.Write(Path, File(Adds, Below));
            var context = repo.Context();
            context.Backups.CurrentTurn = 1;
            context.Backups.Save(repo.Path_(Path));
            repo.Write(Path, how switch { "rename" => File(Below, Adds.Replace("Total_adds_the_lines", "Total_is_the_sum")), "both" => File(Adds, Discount, Below), _ => File(Discount, Below) });

            var found = WeakenedChecks.Found(request, ChangedFile.In(context.Backups, 1), context.Display);
            Assert.Equal(said ? "The request asks to add tests, and Total_adds_the_lines was there before and is gone: another test was written over it. Put it back as it was, next to the new ones." : null, found);
        }
    }
}
