using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>An edit with the old code as the new one, while the text with it says what the new code should have.</summary>
    public class MeantCodeTests
    {
        [Theory]
        [InlineData("Use `ToString` with `CultureInfo.InvariantCulture`.", "x.ToString()", "CultureInfo.InvariantCulture")]
        [InlineData("Use `CultureInfo.InvariantCulture` and `ToString(\"F2\")`, then `CultureInfo.InvariantCulture`.", "x", "CultureInfo.InvariantCulture|ToString(\"F2\")")]
        [InlineData("`StringBuilder`, `List<string>`, `_count`, `Math.Max(a, b)`", "x", "StringBuilder|List<string>|_count")]
        [InlineData("Change `Order.cs` with `edit`: `old_string` is `decimal`, `a + b`, `src/A/Order`", "x", "")]
        [InlineData("The method `Order.Total` is wrong; `Total()` adds up `Lines`.", "x.Lines", "")]
        [InlineData("`TotalPrice` is needed", "decimal Total;", "TotalPrice")]
        [InlineData("No code is named: InvariantCulture.", "x", "")]
        [InlineData("", "x", "")]
        public void The_names_that_the_code_does_not_have(string said, string code, string names) =>
            Assert.Equal(names, string.Join("|", MeantCode.Missing(said, code, name => name == "Total")));

        [Theory]
        [InlineData("I need to add a test case that verifies the behavior when stock is insufficient.", true)]
        [InlineData("I'll add the new `Cancel` method.", true)]
        [InlineData("Adding a new property for the total.", true)]
        [InlineData("재고가 모자란 경우의 테스트를 추가하겠습니다.", true)]
        [InlineData("I need to add a check for null in this method.", false)]
        [InlineData("I add the quantity to the stock in the `Refund` method.", false)]
        [InlineData("The test is wrong. I change it.", false)]
        [InlineData("검사를 추가합니다.", false)]
        [InlineData("", false)]
        public void A_text_that_says_a_member_is_added(string said, bool expected) => Assert.Equal(expected, MeantCode.SaysToAdd(said));

        [Fact]
        public async Task Told_how_to_add_a_member()
        {
            using var repo = new TempRepo();
            var (result, llm, context) = await Run(repo, "I add a method that uses `CultureInfo.InvariantCulture`.");
            Assert.Contains("you wrote that something is added, but new_string is only the code that is there already. Leave that code out of the edit. " +
                            "Call edit with this old_string, the end of the file:\n    }\n}\nand this new_string:\n    }\n<the new member>\n}", result);
            Assert.Null(llm.Requests[2].RequiredToolName);
            Assert.Equal(1, context.Stats[AgentStats.EditNothingAdded]);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task After_a_change_that_was_not_built_a_build_says_what_is_left(bool hasProject)
        {
            using var repo = new TempRepo();
            if (hasProject) repo.Write("Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup></Project>");
            repo.Write("Prices.cs", File);
            repo.Write("Order.cs", "class Order\n{\n    int Total() => 1;\n}\n");
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            var context = repo.Context(config: config);
            var same = new { path = "Prices.cs", old_string = Line, new_string = Line };
            var llm = new ScriptedLlm { KeepsToIt = true }
                .ThenCall("read", new { path = "Prices.cs" }).ThenCall("read", new { path = "Order.cs" })
                .ThenCall("edit", same)
                .ThenCall("edit", new { path = "Order.cs", old_string = "=> 1;", new_string = "=> 2;" })
                .ThenCall("edit", same).ThenCall("edit", same).ThenAnswer("done");
            await new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, "")).RunAsync("Change the total of Order.", NullAgentObserver.Instance, CancellationToken.None);

            string Result(int request) => llm.Requests[request].Messages.Last(m => m.Role == Roles.Tool).Content!;
            if (hasProject)
            {
                Assert.Contains("its cause is in other code", Result(3)); // complete evidence: nothing is changed yet
                Assert.DoesNotContain("Semantic check incomplete", Result(3));
            }
            else
            {
                Assert.Contains("Semantic check incomplete", Result(3));
                Assert.DoesNotContain("its cause is in other code", Result(3)); // no project: cannot rule out this file
                Assert.Contains("Semantic check incomplete", Result(5)); // still retain the build hint below
            }
            Assert.Contains("Nothing was built since you changed Order.cs, so what is left to do is a guess: call build now", Result(5));
            Assert.Contains("build", llm.Requests.Skip(5).Select(r => r.RequiredToolName));
        }

        const string File = "using System.Globalization;\nclass Prices\n{\n    string Write(decimal price)\n    {\n        return price.ToString();\n    }\n}\n";
        const string Line = "        return price.ToString();";

        static async Task<(string Result, ScriptedLlm Llm, ToolContext Context)> Run(TempRepo repo, string said, string model = "qwen3-8b", string? edit = null)
        {
            repo.Write("Prices.cs", File);
            var config = new NexaConfig();
            config.Llm.Model = model;
            var context = repo.Context(config: config);
            var same = new { path = "Prices.cs", old_string = edit ?? Line, new_string = edit ?? Line };
            var llm = new ScriptedLlm { KeepsToIt = true }
                .ThenCall("read", new { path = "Prices.cs" })
                .Then(new ChatResponse { Content = said, ToolCalls = new[] { new ToolCall("1", "edit", System.Text.Json.JsonSerializer.Serialize(same)) } })
                .ThenAnswer("done");
            await new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, "")).RunAsync("Prices are written with a comma.", NullAgentObserver.Instance, CancellationToken.None);
            return (llm.Requests[2].Messages.Last(m => m.Role == Roles.Tool).Content!, llm, context);
        }

        [Fact]
        public async Task The_model_is_told_what_it_left_out_and_writes_the_member_again()
        {
            using var repo = new TempRepo();
            var (result, llm, context) = await Run(repo, "`Write` has to use `CultureInfo.InvariantCulture`:");
            Assert.Contains("You wrote about `CultureInfo.InvariantCulture`, but new_string is the old code once more, without it. new_string has to be the code as it should be after the edit. " +
                            "Now write the whole member, with nothing to copy: call replace_symbol with symbol \"Prices.Write\" and its complete new code.", result);
            Assert.Equal("replace_symbol", llm.Requests[2].RequiredToolName);
            Assert.Equal(1, context.Stats[AgentStats.EditNotAsSaid]);
        }

        [Theory]
        [InlineData("I change `Write` in `Prices`.")]
        [InlineData("")]
        public async Task Without_such_a_name_nothing_is_said_of_it(string said)
        {
            using var repo = new TempRepo();
            var (result, llm, context) = await Run(repo, said);
            Assert.Contains("are identical", result);
            Assert.DoesNotContain("You wrote about", result);
            Assert.Null(llm.Requests[2].RequiredToolName);
            Assert.Equal(0, context.Stats[AgentStats.EditNotAsSaid]);
        }

        [Fact]
        public async Task A_large_model_chooses_the_tool_itself_and_code_outside_of_members_has_none_to_name()
        {
            using var repo = new TempRepo();
            var (result, llm, _) = await Run(repo, "With `CultureInfo.InvariantCulture`:", model: "big-model-400b");
            Assert.Contains("symbol \"Prices.Write\"", result);
            Assert.Null(llm.Requests[2].RequiredToolName);
            (result, llm, _) = await Run(repo, "With `CultureInfo.InvariantCulture`:", edit: "using System.Globalization;\nclass Prices");
            Assert.Contains("new_string has to be the code as it should be after the edit.", result);
            Assert.DoesNotContain("call replace_symbol", result);
            Assert.Null(llm.Requests[2].RequiredToolName);
        }
    }
}
