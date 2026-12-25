using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A type that was to be moved and is now in two files.</summary>
    public class MovedTypesTests
    {
        const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>";
        const string Line = "    /// <summary>A line.</summary>\n    public sealed class OrderLine\n    {\n        public OrderLine(int count) { Count = count; }\n        public int Count { get; }\n    }\n";
        const string Order = "namespace Shop\n{\n" + Line + "\n    public sealed class Order\n    {\n    }\n}\n";
        const string Moved = "namespace Shop\n{\n" + Line + "}\n";

        static TempRepo Shop()
        {
            var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", Project);
            repo.Write("Shop/Order.cs", Order);
            repo.Write("Other/Other.csproj", Project);
            repo.Write("Other/Invoice.cs", "namespace Other { class Invoice { } }\n");
            return repo;
        }

        [Fact]
        public async Task The_edit_that_declares_a_type_again_is_told_where_it_is_already_and_how_to_delete_it()
        {
            using var repo = Shop();
            var context = repo.Context();
            var check = new SemanticEditCheck(new SemanticWorkspace());
            var written = await new WriteTool(check).Run(context, new { path = "Shop/OrderLine.cs", content = Moved });

            Assert.Contains("CS0101", written.Output);
            Assert.Contains("OrderLine is also declared in Shop/Order.cs, lines 4-8. If it was moved here, delete it there: " +
                "replace_symbol with path \"Shop/Order.cs\", symbol \"OrderLine\", new_code \"\" and delete_members true.", written.Output);
            Assert.DoesNotContain("CS0111", written.Output); // what follows from it
            Assert.DoesNotContain("CS0229", written.Output);

            await new ReadTool().Run(context, new { path = "Shop/Order.cs" });
            var asked = await new ReplaceSymbolTool(check).Run(context, new { path = "Shop/Order.cs", symbol = "OrderLine", new_code = "" });
            Assert.True(asked.IsError);
            Assert.Contains("that would delete Shop.OrderLine. Nothing was written.", asked.Output);

            var deleted = await new ReplaceSymbolTool(check).Run(context, new { path = "Shop/Order.cs", symbol = "OrderLine", new_code = "", delete_members = true });
            Assert.False(deleted.IsError);
            Assert.DoesNotContain("CS", deleted.Output.Replace(".cs", ""));
            Assert.Equal("namespace Shop\n{\n    public sealed class Order\n    {\n    }\n}\n", File.ReadAllText(repo.Path_("Shop/Order.cs")).Replace("\r\n", "\n"));
        }

        [Fact]
        public void A_build_that_fails_for_a_type_declared_twice_leads_to_the_other_file()
        {
            using var repo = Shop();
            repo.Write("Shop/OrderLine.cs", Moved);
            var context = repo.Context();
            var next = new NextStep(context);
            context.Verification.Record(new CheckJob { IsDefaultTarget = true }, new CheckReport(CheckOutcome.Failed, "")
            {
                Diagnostics = new[] { new BuildDiagnostic("error", "CS0101", "이미 정의되어 있습니다.", repo.Path_("Shop/OrderLine.cs"), 4, 25, null, null) },
            }, 0);

            var hint = next.After("build", null, ToolResult.Error("failed"));

            Assert.StartsWith("[next] OrderLine is declared in Shop/OrderLine.cs and in Shop/Order.cs, line 4. If it was moved to Shop/OrderLine.cs, delete it there: replace_symbol with path \"Shop/Order.cs\"", hint);
        }

        [Theory]
        [InlineData("OrderLine 클래스를 새 파일 Shop/OrderLine.cs로 옮겨 주세요.", "Shop/OrderLine.cs", "public sealed class OrderLine { }", true)] // without its namespace
        [InlineData("Move OrderLine to a file of its own.", "Shop/OrderLine.cs", Moved, true)]
        [InlineData("OrderLine을 추가해 주세요.", "Shop/OrderLine.cs", Moved, false)]
        [InlineData("Move OrderLine to a file of its own.", "Shop/OrderLine.cs", "namespace Shop { public partial class OrderLine { } }", false)]
        [InlineData("Move OrderLine to a file of its own.", "Shop/Lines.cs", "namespace Shop { public class Lines { } }", false)]
        [InlineData("Move OrderLine to the other project.", "Other/OrderLine.cs", Moved, false)] // a class of the same name in another project is common
        public async Task The_review_says_that_a_moved_type_is_still_in_the_old_file(string request, string file, string content, bool found)
        {
            using var repo = Shop();
            var config = new NexaConfig();
            var llm = new ScriptedLlm().ThenCall("write", new { path = file, content }).ThenAnswer("Moved.").ThenAnswer("OK").ThenAnswer("OK").ThenAnswer("OK");
            var agent = new CodingAgent(llm, StandardTools.Create(), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));

            await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            var review = llm.Requests.SelectMany(r => r.Messages).FirstOrDefault(m => m.Content?.StartsWith("[review]") == true)?.Content ?? "";
            Assert.Equal(found, review.Contains($"OrderLine was added to {file}, and Shop/Order.cs still has it, line 4."));
            Assert.Equal(found ? 1 : 0, agent.Context.Stats[AgentStats.ReviewNotMoved]);
        }
    }
}
