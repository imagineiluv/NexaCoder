using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>An error in a method that nobody asked for: the method can go.</summary>
    public class UnaskedTests
    {
        const string Request = "OrderService는 Inventory 대신 IInventory를 받게 바꿔 주세요. 동작은 그대로 두세요.";
        const string Service = "namespace Shop\n{\n    public class OrderService\n    {\n        public int Total() => 1;\n    }\n}\n";
        const string Create = "\n\n        public int CreateOrder(string name)\n        {\n            return Find(name);\n        }";

        static readonly SemanticEditCheck Check = new(new SemanticWorkspace()); // one for all: reading the assemblies takes most of the time

        static ToolContext Open(TempRepo repo, string request)
        {
            repo.Write("Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Shop/OrderService.cs", Service);
            var context = repo.Context();
            context.Backups.CurrentTurn = 1;
            context.Request = request;
            return context;
        }

        static async Task<ToolResult> Add(ToolContext context, string code)
        {
            await new ReadTool().Run(context, new { path = "Shop/OrderService.cs" });
            return await new EditTool(Check).Run(context, new { path = "Shop/OrderService.cs", old_string = "Total() => 1;", new_string = "Total() => 1;" + code });
        }

        [Fact]
        public async Task A_method_that_nobody_asked_for_can_go()
        {
            const string note = "The error in line 9 is in CreateOrder. This request added CreateOrder: it was not there before, nothing calls it, and the request does not speak of it. " +
                                "Unless the request needs it, do not repair it: take CreateOrder out again (lines 7 to 10).";
            using var repo = new TempRepo();
            var context = Open(repo, Request);
            var first = await Add(context, Create);
            Assert.False(first.IsError);
            Assert.EndsWith("\n" + note, first.Output);
            Assert.Equal(1, context.Stats[AgentStats.EditUnasked]);

            // The same code once more, another edit that leaves it, and the build.
            var again = await new ReplaceSymbolTool(Check).Run(context, new { path = "Shop/OrderService.cs", symbol = "CreateOrder", new_code = Create.Trim().Replace("\n        ", "\n") });
            Assert.True(again.IsError);
            Assert.EndsWith("\n" + note, again.Output);
            var other = await new EditTool(Check).Run(context, new { path = "Shop/OrderService.cs", old_string = "Total() => 1;", new_string = "Total() => 2;" });
            Assert.EndsWith("\n" + note, other.Output);

            repo.Write("build.cmd", "@echo Shop\\OrderService.cs(9,20): error CS0103: The name 'Find' does not exist\r\n@exit /b 1\r\n");
            context.Config.Build.BuildCommand = ".\\build.cmd";
            Assert.EndsWith("\n[hint] Shop/OrderService.cs: " + note, (await new BuildTool(Check).Run(context, new { })).Output);
        }

        [Theory]
        [InlineData("OrderService에 주문을 만드는 메서드를 추가해 주세요.", Create)] // it may be this one
        [InlineData("OrderService에 CreateOrder를 넣어 주세요.", Create)]
        [InlineData(Request, Create + "\n\n        public int Again() => CreateOrder(\"\");")] // a helper of other code
        [InlineData(Request, "\n\n        public override string ToString() => Find();")]
        [InlineData(Request, "\n\n        readonly int _count = Find();")]
        public async Task Otherwise_the_error_is_to_be_repaired(string request, string code)
        {
            using var repo = new TempRepo();
            var result = await Add(Open(repo, request), code);
            Assert.Contains("adds compile errors", result.Output);
            Assert.DoesNotContain("take", result.Output);
        }

        [Fact]
        public async Task New_files_and_tests_are_left_alone()
        {
            using var repo = new TempRepo();
            var tests = await Add(Open(repo, Request), Create.Replace("public int", "[Fact] public int"));
            Assert.Contains("CS0103", tests.Output);
            Assert.DoesNotContain("out again", tests.Output);
            var made = await new WriteTool(Check).Run(Open(repo, Request), new { path = "Shop/New.cs", content = Service.Replace("OrderService", "New").Replace("Total() => 1;", "Total() => 1;" + Create) });
            Assert.Contains("CS0103", made.Output);
            Assert.DoesNotContain("out again", made.Output);
        }
    }
}
